# Warp demo (Aspire)

A one-command, runnable demo of Warp's **outbound adapters**, **durable webhooks** and the **SQS bridge**,
orchestrated with .NET Aspire. It stands up these together:

| Resource | What it is |
|---|---|
| `postgres` | A Postgres container Aspire provisions on the fixed local port **5442**; its connection string is injected into the apps. |
| `floci` | [Floci](https://hub.docker.com/r/floci/floci) (`floci/floci:2.5.0`, the tag the bridge tests pin), an AWS emulator speaking SQS + SNS, on the fixed local port **4576**. Its URL is injected as `Bridge__ServiceUrl`. |
| `migrator` | One-shot: creates the schema, seeds the catalog, and creates the bridge's SQS queues and SNS topic. |
| `partner-api` | An **external** service the demo calls — a vendor API (`/api/orders`, `/api/payments`, `/api/inventory`) **and** a webhook receiver (`/partner/webhooks*`) that verifies Standard Webhooks signatures. |
| `warp-app` | The Warp dashboard app. Registers two outbound adapters (`partner-http`, `partner-refit`) and `AddWebhooks`, runs the worker, and serves `/warp` + the seed endpoints. |
| `warp-worker` | A second Warp server on the same database — shows multi-host job processing. |

This is a **separate solution** (`Warp.Demo.slnx`) so the shipping `Warp.slnx` and CI never pull in Aspire.

## Run it

```bash
# from the repo root
dotnet run --project src/demo/Warp.Demo.AppHost
```

Requirements: the .NET 10 SDK and a container runtime (Docker Desktop / Podman) for the Postgres
container. The Aspire dashboard opens automatically; from it you can open each resource's endpoints and
watch logs and traces.

## See the features in action

1. Open the **`warp-app`** endpoint from the Aspire dashboard, then go to **`/warp`** (login `admin` / `admin`).
2. `POST /seed/adapters` on `warp-app` — enqueues jobs that call the partner API through both adapters.
   - **`/warp/adapters`** now shows `partner-http` (operations `GetOrder` healthy, `CapturePayment` with a
     real error rate, per-**Region** groups, captured request/response bodies on the failed payments) and
     `partner-refit` (`GetInventory`, slow → visible latency).
3. `POST /seed/webhooks` on `warp-app` — dispatches durable webhooks to the partner's three receiver paths.
   - **`/warp/webhooks`** shows deliveries settling: **Delivered** (reliable), retry-then-settle
     (unstable), and **Exhausted** (gone) with the host exhausted-callback logged. Each delivery's attempt
     timeline is the adapter call log keyed by the delivery id.
   - Open the **`partner-api`** `/partner` page to watch the receiver log signed webhooks arrive live.
4. The Aspire dashboard's **Traces** view shows the same adapter `Client` spans and `warp.adapter.*` /
   `warp.webhooks.*` meters (exported via OpenTelemetry), alongside the Warp dashboard's own pages.

`curl` equivalents (replace the port with the `warp-app` URL from the Aspire dashboard):

```bash
curl -X POST http://localhost:<warp-app-port>/seed/adapters
curl -X POST http://localhost:<warp-app-port>/seed/webhooks
```

## How it's wired

- **Adapters** — `warp-app` calls `opt.AddAdapter("partner-http", …)` (typed HTTP client, resilience, and
  the cluster-shared rate limiter) and `opt.AddAdapter<IPartnerApi>("partner-refit", …)` (Refit). The
  jobs live in `Warp.Test.Shared/Adapters/PartnerIntegration.cs`; the registration is in
  `Warp.TestApp/Program.cs`. Partner jobs run on a dedicated `partner` queue only `warp-app` polls.
- **Webhooks** — `opt.AddWebhooks(w => w.OnDeliveryExhausted<DemoWebhookExhaustedHandler>())`. Deliveries
  are sent both from an endpoint (`/seed/webhooks`) and from inside a job (`NotifyPartnerWebhookRequest`),
  signed with Standard Webhooks; the partner receiver verifies the signature.
- **Postgres** — provisioned by the AppHost (`AddPostgres("postgres").AddDatabase("TestContext")`); the
  connection string is injected as `ConnectionStrings:TestContext`. No manual DB setup. The container is
  published on host port 5442 with the demo credentials `postgres`/`admin` — Docker publishes it on
  all host interfaces, so it is reachable from the LAN, not just loopback (demo-only; do not run this on
  an untrusted network) — so you can attach `psql` or a
  GUI client to the running demo database (`psql -h 127.0.0.1 -p 5442 -U postgres -d TestContext`). The
  standalone `appsettings.json` of `Warp.TestApp` / `Warp.TestWorker` — used when you run those projects
  WITHOUT the AppHost — points at that same **server**, but at its own `warp` database, which you create
  yourself as before; the AppHost provisions `TestContext`. 5442 is deliberately clear of the usual
  5432-5434 range and of the ephemeral range Docker draws random published ports from.

## SQS bridge

The AppHost runs Floci and the migrator creates the broker topology the bridge needs (the bridge itself never
creates queues or topics) — see `Warp.Test.Shared/Bridge/DemoBridge.cs`:

The demo tells an order story: the orders app (`warp-app`) sends `OrderPlacedEvent` to a queue and publishes
`OrderPaidEvent` to a topic, the fulfilment side (`warp-worker`) receives both.

| Queue | Fed by | Received by |
|---|---|---|
| `orders` | `warp-app`, which sends every `OrderPlacedEvent` job there (type attribute `Type: OrderPlacedEvent`, the default) | `warp-worker`'s `sqs:fulfilment` listener, as a `FulfilOrder` job |
| `fulfilment-order-events` | the `order-events` SNS topic, to which `warp-app` publishes every `OrderPaidEvent` job (`ToTopic`); one kind of event, subscription with raw delivery **off**, so the listener unwraps the SNS envelope with `SqsMappers.Sns` | `sqs:order-events`, as a `RecordOrderPayment` job |
| `partner-shipments` | `warp-app`, which sends `PartnerShipmentNotice` jobs there for a shipping partner | nobody in Warp: a send-only queue |
| `supplier-stock` | a supplier system that is not Warp (the seed endpoints use the AWS SDK directly) sending several types; after two receives an unmappable message moves to `supplier-stock-dlq` | `sqs:supplier-stock`, as a `StockLevelChanged` job |

The registrations (`Warp.Test.Shared/Bridge/DemoBridgeRegistration.cs`):

```csharp
// both apps
opt.UseAwsBridge(x =>
{
    x.Send<OrderPlacedEvent>().ToQueue(ordersUrl);
    x.Send<PartnerShipmentNotice>().ToQueue(partnerShipmentsUrl);   // nobody in Warp listens: send-only
    x.Send<OrderPaidEvent>().ToTopic(orderEventsTopicArn);           // SNS fans it out to its subscriptions
});

// warp-worker
opt.AddSqsListener(ordersUrl, x =>
{
    x.Queue = "bridge-in";
    x.Mapper = BridgeMappers.TypeAttribute().Map<FulfilOrder>(nameof(OrderPlacedEvent)); // the classes differ on purpose
});
opt.AddSqsListener(orderEventsUrl, x =>
{
    x.Queue = "bridge-in";
    x.Mapper = SqsMappers.Sns(BridgeMappers.OneType<RecordOrderPayment>()); // one kind of message: no type lookup
});
opt.AddSqsListener(supplierUrl, x =>
{
    x.Queue = "bridge-in";
    x.Mapper = BridgeMappers.TypeAttribute().Map<StockLevelChanged>(); // wire name = class name
});
```

A queue with one kind of message and no envelope is one line: `opt.AddSqsListener(url, x => x.Receive<T>())`.

The send is registered on **both** apps (`AddDemoBridgeSend`): `warp-app` stages the job and lists the queue as a
send target, `warp-worker` executes the job, so the bridge has to be its handler there. The three listeners run on
`warp-worker` (a listener is a server's background service) and put their jobs on the `bridge-in` Warp queue,
which the worker drains. Without `Bridge__ServiceUrl` (running the apps without the AppHost) none of this is
registered.

Seed endpoints on `warp-app` (no login; each returns the `reference` its payload carries):

```bash
curl -X POST 'http://localhost:5104/seed/bridge/send?count=5'   # Warp → SQS → Warp
curl -X POST 'http://localhost:5104/seed/bridge/partner?count=3' # notices to partner-shipments (send-only)
curl -X POST http://localhost:5104/seed/bridge/foreign          # a raw message on supplier-stock
curl -X POST http://localhost:5104/seed/bridge/sns              # Warp → SNS → SQS → Warp (an OrderPaidEvent job)
curl -X POST http://localhost:5104/seed/bridge/unmappable       # a type no mapper knows → an issue, no job
curl -X POST http://localhost:5104/seed/bridge/duplicate        # two messages with one warp-message-id → one job
curl 'http://localhost:5104/seed/bridge/jobs?reference=<reference>'   # the jobs that payload became
curl -X POST 'http://localhost:5104/seed/bridge/pause-fulfilment?seconds=120'  # hold back sqs:fulfilment (demo-only)
```

`pause-fulfilment` is demo-only (`DemoIntakeGate`): warp-worker's SQS client answers "no messages" for the
`orders` queue for that long, so orders pile up at the broker (the Bridges page's **Waiting**) and then show a
spike in the wait in the queue. The listener itself keeps running; Warp is unaware of it.

Then look at `/warp/bridges` (queues, listener state, counts, wait, depth), a received job's page (**Received
from**, the **Via** SNS topic, the link to the sending job), its trace (the queue between the two jobs),
`/warp/issues` → **Bridge**, and `/warp/topology`. To poke at the queues yourself:
`aws --endpoint-url http://localhost:4576 sqs list-queues` (any credentials, region `us-east-1`).

## Live end-to-end tests

`src/ui/e2e-live` holds Playwright specs that boot this whole stack (`playwright.aspire.config.ts` runs
`dotnet run --project ../demo/Warp.Demo.AppHost`), drive real work and assert on what the dashboard shows.
They are not part of `dotnet test`; CI runs them nightly (and on demand) in the `e2e-live` workflow (`.github/workflows/e2e-live.yml`).

```bash
cd src/ui
npm install
npx playwright install chromium            # once
npm run test:e2e:live                      # every live spec
npm run test:e2e:live -- e2e-live/sqs-bridge.spec.ts
WARP_REUSE_STACK=1 npm run test:e2e:live   # against a stack you already started from THIS checkout
```

Walkthrough screenshots of the bridge UI (not part of the run above, several minutes of seeded traffic, PNGs into a
folder outside the repo): `WARP_SHOTS_DIR=/some/dir npx playwright test --config playwright.aspire-shots.config.ts`
(`e2e-live/bridge-walkthrough.shots.ts`).

Needs Docker (Postgres and Floci images are pulled on the first run) and the ports 5104, 5230, 5442 and 4576
free. `sqs-bridge.spec.ts` covers: send → receive with both job pages and the sender link, the trace with the queue
between the two jobs, a foreign message whose trace starts at the queue, a Warp send through the SNS topic (the
topic badge, the sender link, one trace, the topic row), a duplicate
processed once, an unmappable message as a bridge issue with no job, the Bridges page numbers (wait, wait for a
worker, depth) and the topology's queue nodes. It does **not** cover stopping and restarting the listener's host:
the harness has no handle on a single Aspire resource (no Aspire CLI, and the Aspire dashboard needs a login
token), and `warp-worker` is also the demo's only job executor.
