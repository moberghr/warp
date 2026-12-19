---
sidebar_position: 14
---

# Message Broker Bridges (SQS, SNS)

Applications on AWS talk to other systems through SQS and SNS: partners, other accounts, services that don't run Warp. The usual hand-built version is an outbox table and a drain loop on the way out, an inbox table and a receive loop on the way in, and none of it has an attempt count, a failed state, a dashboard or a limit on poison messages.

A bridge replaces that code for an application that already runs Warp. It works **at the edges**: SQS does not become Warp's transport, and Warp services keep talking through the job table.

- **Outbound:** enqueueing a mapped type sends it to an SQS queue or publishes it to an SNS topic. The send is an ordinary Warp job, saved in the same transaction as your business data, so the job row is the outbox row.
- **Inbound:** a listener turns each SQS message into an ordinary Warp job, de-duplicated through Warp's inbox, then deletes it from SQS.

Everything after that is Warp as it is: retries and `Decide`, scheduling, the dashboard, issues, notifiers.

The broker-neutral part (the listener loop, the mappers, de-duplication, the send job, the dashboard) lives in Core under `Warp.Core.Bridging`. `Moberg.Warp.Bridge.Aws` holds only the AWS calls, so Core takes no AWS dependency.

## Setup

```bash
dotnet add package Moberg.Warp.Bridge.Aws
```

The bridge uses the `IAmazonSQS` and `IAmazonSimpleNotificationService` registered in DI, or, when one is not, a default client (the AWS credential chain, the region from the environment). Credentials never go into Warp configuration.

**Permissions.** A listener needs `sqs:ReceiveMessage` and `sqs:DeleteMessage` on its queue (plus `kms:Decrypt` for an encrypted one); a send needs `sqs:SendMessage` on its queue, or `sns:Publish` on its topic. Grant `sqs:GetQueueAttributes` on a listened queue too if you want the Bridges page to show its depth: each listener reads `ApproximateNumberOfMessages` and `ApproximateNumberOfMessagesNotVisible` about once a minute. Without the permission the read fails quietly (logged at Debug) and the page shows a dash. Warp does not create queues, topics or subscriptions: they belong to your infrastructure code.

### The migration

Inbound de-duplication uses Core's inbox table, `ReceivedMessage` (`id`, `source`, `received_at`, and for the queue page's recent messages the queue id, the job id, the broker's message id, the mapped type name and the sent time; never the body). The queue page's sent list uses a second table, `SentMessage` (queue id, send time, send job id, message id, type name, send duration). Like the add-on tables both are always in the schema, so add one migration to the project that owns your Warp migrations before deploying servers of this version:

```bash
dotnet ef migrations add WarpBridgeMessages
```

The migration is additive. Rows are removed by `ExpirationCleanup` once they are older than `ReceivedMessageRetention` (default 4 days, SQS's default message retention) and `SentMessageRetention` (default 1 day). Keep `ReceivedMessageRetention` at least as long as the queue's retention period, so as long as SQS can redeliver a message: a redelivery older than it is no longer recognised as a duplicate. The inbox holds one row per message received in that window, so at the default it holds about four days of received messages: four times as many rows as a 1-day retention for the same traffic.

## Sending

```csharp
// On every process that runs jobs (AddWarpServer): the bridge is the type's handler there.
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.UseAwsBridge(sqs =>
    {
        sqs.Send<CardPurchased>().ToQueue("https://sqs.eu-west-1.amazonaws.com/123456789012/purchases");
    });
});

// Anywhere you publish: the send is staged with your own changes.
await publisher.Enqueue(new CardPurchased(orderId, amount));
await db.SaveChangesAsync();
```

`Send<T>()` makes the bridge the type's job handler, in the process that registers it. Register it on **every process that runs jobs** (`AddWarpServer`): a worker without it has no handler for the type, and the job fails there. A publish-only host needs it only to list the queue as a send target on its dashboard. Consequences:

- **A sent type cannot also have a local handler.** The host fails at startup if it does. The source generator knows the type is handled (no WARP003).
- **Each message is one Warp job.** It runs as soon as a worker claims it. A failed send is a job failure: retry, `Decide`, `Failed` in the dashboard, an issue.
- **The payload is on the job row**, visible in the dashboard like any job.
- Use Warp's `Schedule` for delays, not SQS `DelaySeconds`.
- **Standard queues and topics only.** A FIFO target (`.fifo`) is refused at registration: the bridge sets no message group or de-duplication id. Listening on a FIFO queue works.

The message body is the serialized job. Warp adds up to four message attributes (strings): the type attribute (`Type: CardPurchased`, the class's simple name; `.TypeAttribute("Kind", "card-purchased")` names it otherwise), `warp-message-id` (the send job's id) and `traceparent`, so a receiving Warp joins the sender's trace and de-duplicates a retried send, and `warp-metadata`, below. A generic type has no default name (``Envelope`1`` is a .NET detail a non-.NET peer should not have to match): give it one with `TypeAttribute`.

**The job's metadata travels with it.** A tenant or correlation id you set as job metadata (`JobParameters.Metadata`, a publish behaviour) goes in one `warp-metadata` attribute, a JSON object, and a receiving Warp restores each entry as a metadata key of the job it creates, under the same name and type (string, number, bool, date). Only your keys travel: Warp's own are left out, which are keys starting with `Warp` (the bridge's source and target facts), keys starting with `attr.` (a received message's attributes) and Warp's policy stamps and deadlines (retry, timeout, rate limit, concurrency, NoRestart). On the receiving side the restored keys are written before the source facts, so a sender cannot overwrite those, and before the listener's `Metadata` hook, so you still can. The attribute counts toward the message's size. When the target's readers are other systems that should not see it, leave it out with `.WithoutMetadata()` (Core: `BridgeSendOptions.CarryMetadata = false`). A message from a non-Warp sender is unchanged: its attributes are copied as `attr.<name>`.

**Restored metadata is not trusted.** The restored keys come from the message, not from Warp: a listener restores the `warp-metadata` attribute of any message, not only one a Warp sender wrote. So anyone who can write to the queue can set host metadata keys (a tenant, a user, a correlation id) on the job it receives, just as they can set the body. Warp's own keys are filtered out on the receiving side too, so a message cannot set the source facts, policy stamps or deadlines. A handler must not treat restored keys as trusted, for authorisation or anything else. The listener's `Metadata` hook runs after the restore and can strip or overwrite any key:

```csharp
sqs.Metadata((message, meta) =>
{
    meta.Remove("tenant");             // drop a key the queue's writers must not choose
    meta["source-queue"] = "orders";   // or overwrite it with a value you trust
});
```

**Message size.** The body and Warp's attributes count toward the broker's limit: 1 MiB per SQS message (10 attributes at most), and on SNS the topic's `MaximumMessageSize`, 256 KiB by default and up to 1 MiB, attributes included. A larger message fails the send job like any other send error; Warp does not check the size first.

### Many types to one target

When the types you send share an interface or base class of your own, one line sends them all:

```csharp
public interface IIntegrationEvent;
public sealed class OrderPlaced : IJob, IIntegrationEvent { /* … */ }
public sealed class OrderCancelled : IJob, IIntegrationEvent { /* … */ }

opt.UseAwsBridge(sqs =>
{
    sqs.SendAll<IIntegrationEvent>().ToQueue(eventsUrl);       // OrderPlaced, OrderCancelled, … each as Type: <class name>
    sqs.Send<OrderCancelled>().ToQueue(cancellationsUrl);      // except this one (in either order)
});
```

Every job type assignable to the marker is registered as if by its own `Send<T>()`, with the class's simple name as its type attribute. The types are the job contracts Warp's source generator records for each assembly that references it, read when the send is registered; nothing is scanned while jobs run. An explicit `Send<T>()` of a matched type wins. The host refuses to start, naming the type, when a marker matches nothing, when a matched type is generic (it has no default name: send its closed types with `Send<T>()` and a name), when two markers send the same type to different places, or when a matched type also has a local handler. The source generator treats every type matching a `SendAll<TMarker>()` marker as handled (no WARP003).

### Queue or topic

```csharp
opt.UseAwsBridge(aws =>
{
    aws.Send<ShipmentRequested>().ToQueue(warehouseQueueUrl);             // point to point
    aws.Send<OrderPaid>().ToTopic("arn:aws:sns:eu-west-1:123456789012:order-events");
    aws.SendAll<IIntegrationEvent>().ToTopic(integrationEventsArn);
});
```

- **`ToQueue(url)`**: the sender names the receiver's queue. Use it for a command meant for one known system (a partner's inbox queue, a service you call).
- **`ToTopic(arn)`**: the sender names the event's topic; SNS delivers a copy to every subscription, and receivers add or remove themselves without a change to the sender. Use it for an event several systems may want.

A topic send is the same job and the same message as a queue send: the body is the serialized job, and the type attribute, `warp-message-id` and `traceparent` go as SNS message attributes, which SNS hands on to each subscribed queue. Without raw message delivery they arrive in the envelope (listen with `SqsMappers.Sns(...)`, and the job records the topic it came **via**); with raw delivery SNS copies them to SQS message attributes and the body arrives as it was sent (listen with a plain mapper; the job then has no record of the topic). Either way the receiving Warp maps the type, de-duplicates a retried send on `warp-message-id` and joins the sender's trace. A subscription with raw delivery passes at most ten attributes to its queue (Warp sends four at most); the size limits are under **Message size** above. A FIFO topic (`.fifo`) is refused at registration, as a FIFO queue is. Warp adds no X-Ray header on publish (SNS has none to set); the trace travels in `traceparent`, which a receiving Warp prefers over an `AWSTraceHeader` the topic's active tracing may add. A topic is send-only: `AddSqsListener` refuses an SNS ARN at registration (listen on a queue subscribed to the topic).

## Listening

```csharp
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    // A queue that carries one kind of message: every message is a PaymentReceived.
    opt.AddSqsListener("https://sqs.eu-west-1.amazonaws.com/123456789012/payments", sqs => sqs.Receive<PaymentReceived>());

    // A queue that carries several, told apart by the Type attribute a Warp send writes (the class name).
    opt.AddSqsListener("https://sqs.eu-west-1.amazonaws.com/123456789012/purchases", sqs =>
    {
        sqs.Queue = "sqs-purchases";                         // the Warp queue the jobs go to (default: the default queue)
        sqs.Mapper = BridgeMappers.TypeAttribute()
            .Map<CardPurchased>()                             // Type: CardPurchased
            .Map<CardRefunded>("refund");                     // a name the sender chose
        sqs.Metadata((message, meta) => meta["tenant"] = "t-1");   // optional
    });
});

[Retry(5)]
public class PaymentReceivedHandler(AppDbContext db) : IJobHandler<PaymentReceived> { /* … */ }
```

A listener is a `WarpBackgroundService` that runs on every server, named `sqs:<queue name>` unless you set `Name`. Names must be unique: two queues that end in the same name (in two accounts or regions) are refused at registration until one gets a `Name`. Each loop:

1. **Receives** up to `MaxMessages` (1–10, default 10) with a long poll of `WaitTimeSeconds` (1–20, default 20). The next receive starts as soon as one returns, so a short poll (0) is refused at registration: on an empty queue it would be a tight loop of billed requests.
2. **Maps** each message to a job. Message attributes are copied into job metadata (`attr.<name>`), and the `Metadata` hook can add more.
3. **Inserts** the job and an inbox row in one transaction, on Warp's own server context, not your `DbContext`: the job goes through the same publish pipeline as `IPublisher` (publish behaviours, a `Total` timeout's deadline, trace, the worker wake), but **interceptors and `SaveChanges` overrides on your `DbContext` do not see bridge-received jobs**. The inbox id is derived from the queue URL and the message's key: the sender's `warp-message-id`, else the SNS `MessageId` (an enveloped message from another sender), else the SQS `MessageId`. A Warp send retried through a topic is a new publish with a new SNS `MessageId` but the same `warp-message-id`, so it is still one job. A duplicate id means "already received": no second job. If a batch hits a duplicate, the listener falls back to one message at a time.
4. **Deletes** the messages from SQS after the commit, duplicates included. A failed delete means a redelivery, which the inbox drops.

**Throughput.** A listener saves and commits once per received batch, and its loop is sequential, so `MaxMessages = 1` means one commit per message and a much lower receive rate. Keep the default 10 unless you need fewer in flight, and add listeners on the same queue (each with its own `Name`) to receive faster.

The job continues the sender's trace from `traceparent` (an SNS envelope's included), else from `AWSTraceHeader`.

**What de-duplication covers:** SQS delivering the same message again, and a Warp sender retrying a send (to a queue or a topic). A sender that sends the same thing twice produces two messages, so handlers must still be idempotent.

### Mappers

| Mapper | Type comes from |
|---|---|
| `sqs.Receive<T>()` / `BridgeMappers.OneType<T>()` | nowhere: every message is a `T` (a queue that carries one kind) |
| `BridgeMappers.TypeAttribute(name = "Type")` | a message attribute: `.Map<T>()` takes the class's simple name, the name a Warp send of `T` writes; `.Map<T>("name")` any other |
| `SqsMappers.Sns(inner)` | unwraps the SNS envelope of a topic subscription, keeps its message attributes and `MessageId`, then runs `inner` |

The body is JSON (camelCase, case-insensitive by default; each mapper takes `JsonSerializerOptions`). No mapper reads a .NET type name from the message: the type is always one you registered.

```csharp
sqs.Mapper = SqsMappers.Sns(BridgeMappers.OneType<OrderPlaced>());
sqs.Mapper = SqsMappers.Sns(BridgeMappers.TypeAttribute().Map<OrderPlaced>().Map<OrderCancelled>());
```

A custom `IBridgeMessageMapper` returns `BridgeMapResult.Mapped(message, typeName, (publisher, parameters) => ...)`. The `IPublisher` its delegate is handed stages on Warp's server context and only stages (`SaveChangesAsync` throws: the listener saves the job with its inbox row). Whichever overload the delegate calls, `Enqueue`, `Schedule` or `Publish` for an `IMessage`, the row gets the listener's queue and metadata (the source facts, restored `warp-metadata`, `attr.*`, the `Metadata` hook's entries) unless the delegate passes its own.

A custom `IBridgeMessageMapper` can also return the job types it produces from `JobTypes` (optional; empty by default), so the topology draws an edge from its queue to each. The built-in mappers do, and the SNS envelope mapper forwards its inner mapper's.

### Unmappable messages

A message no mapper can map (unknown type, a body that won't parse) creates no job and is **left in the queue**, so SQS's own redrive policy moves it to your dead-letter queue. That needs no extra permission on a queue someone else owns. On a FIFO queue such a message blocks its group until redrive.

The listener records each one as an [issue](./error-grouping.md) with the source **bridge**, grouped like any exception issue, by its type and the frame that threw it, when the mapper or staging threw, and per queue when there is no exception (an unknown type). The issue holds the mapper's reason and never the message body; an unknown type name is shown in the reason, cut to 128 characters with line breaks (Unicode line and paragraph separators included) and other control characters replaced by `?`.

## In the dashboard

Everything below works the same for messages a Warp application sent and for messages from any other sender, and the dashboard treats the broker kind as a plain string.

- **Job detail.** A send job carries a **Sent to SQS `<queue>`** (or **Sent to SNS `<topic>`**) badge, a received job **Received from SQS `<queue>`**. The Bridge card shows the address, the broker's message ids, the SNS topic it came **via**, the time the message **waited at the broker** (SQS's sent time to the job's creation) and the delivery attempt when above 1. When the sender was Warp, the received job links to the **sender's job** if that job is in the same database, and shows its id as text otherwise.
- **Trace.** The waterfall draws the queue as a row of its own, the wait in SQS, between the send job and the received job, so the gap between them is explained. A job received from a non-Warp sender shows the queue as the trace's origin. A send whose message no job in the trace received ends in its queue. A message that crossed a topic into the queue is named by both: **SNS `order-events` → SQS `fulfilment-order-events`**, one row (the wait is the queue's; SNS reports no time of its own). The job graph draws the same queue node.
- **Bridges page.** One row per external queue or topic, received from (*in*), sent to (*out*) or both (a topic is always *out*, and has no depth), over a window you pick (1 hour to 7 days): its listeners' state (*running*, *failing* when an instance faulted or the last receive failed, *stopped* when no server runs it) and last receive, messages received and sent, the time messages **waited in the queue** (median and p95), duplicates, and failures (unmapped, failed receives, failed sends). Where a listener polls the queue, the row also shows its depth: messages waiting and in flight, as the broker last reported them (about once a minute; approximate; SQS gives no age for the oldest message without CloudWatch). A row opens the queue's charts: throughput per minute in both directions, failures and duplicates over time, how long sends took, and the **wait for a worker** on the Warp queue each listener feeds (the [queue metrics](./queue-metrics.md) of that queue, for every job on it). Under them, the queue's **recent messages**, newest first, in each direction the application uses it (a tab each when both): **received**, each with its received time, type, the job it became (linked, with its current state), the wait at the broker and the message id, from the inbox rows (so within `ReceivedMessageRetention`; duplicates and unmappable messages make no row, the latter are under Issues); and **sent**, each with its send time, type, the send job (linked, with its state), how long the send took and the message id, from `SentMessage` rows the send-stats flusher writes in batches off the job (best effort: a crash can drop the last few seconds; failed sends are their jobs' failures, not rows; kept for `SentMessageRetention`, 1 day by default). The page shows in the nav of any process that shares the database, a dashboard-only host included, once a server has run a listener or sent through a bridge.
- **Topology.** Queues appear as nodes: a sent job type has an edge to its queue on the right, and a listener's queue on the left has an edge to each job type its mapper produces. A process that runs no listener (a dashboard-only host) draws the listener queues too, from the job types each listener records when it starts.
- **Issues.** Unmappable messages, under the **Bridge** source filter.

All of it is read from the job's metadata, Warp's counters and the registrations: the bridge adds no table besides the inbox (`ReceivedMessage`) and the sent list (`SentMessage`). The counts are time-bucketed counters (`bridgeq:` keys) kept for the same retention tiers as the other metrics ([metrics retention](./metrics-retention.md)); the waits are bucket histograms, so a median reads as the bucket it falls in (250 ms, 1 s, 1 min, 15 min, 1 h, 6 h, 1 day). Send counts are recorded in memory by the send job and written in batches off the job (they can show up a fraction of a second after the send), so a process that crashes loses its last few seconds of send counts, never a send.

### Not yet

- Filtering the job list by queue, and a link from a send job to the jobs received from it, need an indexed column and are not built yet. The received job links to its sender, not the other way round.

## Next steps

- [Outbox Pattern](./outbox-pattern.md): why staging the send with your changes matters
- [Tracing](./tracing.md): the trace screen a received job joins
- [Error Grouping](./error-grouping.md): where unmappable messages are counted
