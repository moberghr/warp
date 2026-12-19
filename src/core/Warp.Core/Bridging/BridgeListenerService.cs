using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Events;
using Warp.Core.Helper;
using Warp.Core.Logging;
using Warp.Core.Notifications;

namespace Warp.Core.Bridging;

// One per listener, on every server. Receive → map → insert job + ReceivedMessage in one transaction →
// acknowledge after commit. A message is acknowledged only once its job (or an earlier delivery's job) is
// committed; anything else stays at the broker and comes back, or goes to the broker's dead-letter queue.
internal sealed class BridgeListenerService<TContext> : WarpBackgroundService
    where TContext : DbContext
{
    /// <summary>The issue type of a message its mapper rejected without throwing.</summary>
    internal const string UnmappableErrorType = "UnmappableMessage";

    private readonly BridgeListenerOptions _options;
    private readonly BridgeEndpoint _endpoint;
    private readonly string _name;
    private readonly IBridgeMessageMapper _mapper;
    private readonly IBridgeBroker _broker;
    private readonly IServiceScopeFactory _scopes;
    private readonly IErrorOccurrenceRecorder _errors;
    private readonly TimeProvider _time;
    private readonly WarpConfiguration _configuration;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly IWarpNotificationTransport _transport;
    private readonly ILogger<BridgeListenerService<TContext>> _logger;
    private readonly string _queueId;
    private readonly int _fineMinutes;
    private bool _depthSupported = true;
    private long? _receiveMarkedAt;
    private bool _errorSinceReceiveMark;

    public BridgeListenerService(
        BridgeListenerOptions options,
        IBridgeBroker broker,
        IServiceScopeFactory scopes,
        IErrorOccurrenceRecorder errors,
        TimeProvider time,
        WarpConfiguration configuration,
        ServerTaskSignals<TContext> signals,
        IWarpNotificationTransport transport,
        ILogger<BridgeListenerService<TContext>> logger)
    {
        _configuration = configuration;
        _signals = signals;
        _transport = transport;
        _errors = errors;
        _fineMinutes = configuration.FineResolutionMinutes;
        _options = options;
        _endpoint = broker.Describe(options.Address);
        _name = ResolveName(options, _endpoint);
        _mapper = options.Mapper!;
        _broker = broker;
        _scopes = scopes;
        _time = time;
        _logger = logger;
        _queueId = BridgeQueueKeys.QueueId(_endpoint.Kind, _endpoint.Address);
    }

    public override string Name => _name;

    internal static string ResolveName(BridgeListenerOptions options, BridgeEndpoint endpoint) =>
        options.Name ?? $"{endpoint.Kind}:{endpoint.Name}";

    internal async Task<BridgePollOutcome> PollOnceAsync(CancellationToken ct)
    {
        var messages = await _broker.ReceiveAsync(_options.Address, _options.MaxMessages, ct);
        if (messages.Count == 0)
        {
            return BridgePollOutcome.Empty;
        }

        return await ProcessAsync(messages, ct);
    }

    // The listener's identity row (BridgeListenerStats.Identity): any process can list the listener from it, a
    // dashboard-only host included. Best effort: a listener that could not register still receives.
    internal async Task RegisterAsync()
    {
        var registration = new BridgeListenerRegistration(Name, _endpoint.Kind, _endpoint.Address, _options.Queue, []);
        var key = BridgeListenerStats.Identity(registration);
        if (key.Length > BridgeListenerStats.MaxKeyLength)
        {
            _logger.LogInformation("Bridge listener {Listener} has an identity too long to register; only processes that register it list it", Name);

            return;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            var now = _time.GetUtcNow().UtcDateTime;
            await BridgeListenerStats.MarkAsync(context, key, now, CancellationToken.None);

            // The job types it produces, for the topology's receive edges in a process without the listener.
            var jobTypes = _options.Mapper!.JobTypes
                .Select(x => BridgeListenerStats.JobType(registration, BridgeListenerJobType.NameOf(x)))
                .Where(x => x.Length <= BridgeListenerStats.MaxKeyLength);
            foreach (var jobType in jobTypes)
            {
                await BridgeListenerStats.MarkAsync(context, jobType, now, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bridge listener {Listener} could not register itself for the dashboard", Name);
        }
    }

    // The queue's depth for the Bridges page, from the broker's optional GetDepthAsync; a broker that returns null is not
    // asked again. Best effort: a failure is logged and retried at the next interval, never stops the receive loop.
    internal async Task PollDepthAsync(CancellationToken ct)
    {
        try
        {
            var depth = await _broker.GetDepthAsync(_options.Address, ct);
            if (depth is null)
            {
                _depthSupported = false;

                return;
            }

            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            await BridgeListenerStats.SetAsync(context, BridgeListenerStats.Depth(_queueId), depth.Messages, ct);
            if (depth.InFlight is { } inFlight)
            {
                await BridgeListenerStats.SetAsync(context, BridgeListenerStats.InFlight(_queueId), inFlight, ct);
            }

            if (depth.OldestMessageAge is { } age)
            {
                await BridgeListenerStats.SetAsync(context, BridgeListenerStats.OldestAge(_queueId), (long)age.TotalMilliseconds, ct);
            }

            await BridgeListenerStats.SetAsync(context, BridgeListenerStats.DepthAt(_queueId), new DateTimeOffset(_time.GetUtcNow().UtcDateTime).ToUnixTimeMilliseconds(), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: the loop ends on its own check.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bridge listener {Listener} could not read its queue's depth; it tries again in {Interval}", Name, BridgeListenerStats.DepthInterval);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var registeredAt = _time.GetTimestamp();
        long? depthPolledAt = null;
        await RegisterAsync();
        while (!ct.IsCancellationRequested)
        {
            if (_depthSupported && (depthPolledAt is null || _time.GetElapsedTime(depthPolledAt.Value) >= BridgeListenerStats.DepthInterval))
            {
                depthPolledAt = _time.GetTimestamp();
                await PollDepthAsync(ct);
            }

            if (_time.GetElapsedTime(registeredAt) >= BridgeListenerStats.RegistrationInterval)
            {
                registeredAt = _time.GetTimestamp();
                await RegisterAsync();
            }

            try
            {
                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bridge listener {Listener} failed a receive; retrying in {Delay}", Name, _options.ErrorDelay);
                await RecordReceiveErrorAsync();
                try
                {
                    await Task.Delay(_options.ErrorDelay, _time, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task<BridgePollOutcome> ProcessAsync(IReadOnlyList<BridgeReceivedMessage> messages, CancellationToken ct)
    {
        var toCommit = new List<Received>(messages.Count);
        var toAcknowledge = new List<BridgeReceivedMessage>(messages.Count);
        var seen = new HashSet<Guid>();
        var unmapped = 0;
        var duplicates = 0;

        foreach (var message in messages)
        {
            var (result, mapperError) = Map(message);
            if (!result.IsMapped)
            {
                unmapped++;
                _logger.LogWarning(
                    "Bridge listener {Listener} left message {MessageId} at the broker for redrive: {Reason}",
                    Name,
                    message.MessageId,
                    result.Failure);
                await RecordUnmappableAsync(message, result, mapperError, ct);
                continue;
            }

            var mapped = result.Message!;

            // The sender's warp-message-id first: a Warp send retried through an SNS topic is a new publish with a
            // new SNS MessageId, but the same warp-message-id. Then the envelope's key, then the broker's id.
            // A blank value is no key: every message carrying one would share a single inbox id.
            var key = NonBlank(mapped.Attributes.GetValueOrDefault(BridgeAttributeNames.WarpMessageId))
                ?? NonBlank(mapped.DeduplicationKey)
                ?? message.MessageId;
            var inboxId = BridgeInboxId.Create(_options.Address, key);

            // The same key twice in one receive: EF would refuse to track two inbox rows with one id.
            if (!seen.Add(inboxId))
            {
                duplicates++;
                toAcknowledge.Add(message);
                continue;
            }

            toCommit.Add(new Received(message, result, inboxId));
        }

        // A message whose metadata hook or Enqueue delegate throws is taken out and treated as unmappable (an issue, left
        // at the broker); the rest are committed without it.
        var attempt = CommitAttempt.Committed();
        while (toCommit.Count > 0)
        {
            attempt = await TryCommitAsync(toCommit, ct);
            if (attempt.Poisoned is not { } poisoned)
            {
                break;
            }

            toCommit.Remove(poisoned.Item);
            unmapped++;

            // The exception's type only (§1.2): it comes from host code that may quote the body. Its stack frames are on the
            // issue recorded next, never its message.
            _logger.LogWarning(
                "Bridge listener {Listener} left message {MessageId} at the broker for redrive: staging its job threw {ExceptionType}",
                Name,
                poisoned.Item.Message.MessageId,
                poisoned.Error.GetType().FullName);
            await RecordUnmappableAsync(poisoned.Item.Message, BridgeMapResult.Unmapped($"staging the job threw {poisoned.Error.GetType().Name}", poisoned.Item.Result.TypeName), poisoned.Error, ct);
        }

        var created = 0;
        var failed = 0;
        if (toCommit.Count > 0)
        {
            if (attempt.Saved)
            {
                created = toCommit.Count;
                toAcknowledge.AddRange(toCommit.Select(x => x.Message));
            }
            else
            {
                // A duplicate fails the whole batch; one at a time tells the duplicates from the new ones.
                foreach (var item in toCommit)
                {
                    var single = toCommit.Count > 1 ? await TryCommitAsync([item], ct) : attempt;
                    if (single.Poisoned is { } retryPoisoned)
                    {
                        // Staging succeeded in the batch but threw now: the same unmappable path as above, not a failed save.
                        unmapped++;
                        _logger.LogWarning(
                            "Bridge listener {Listener} left message {MessageId} at the broker for redrive: staging its job threw {ExceptionType}",
                            Name,
                            item.Message.MessageId,
                            retryPoisoned.Error.GetType().FullName);
                        await RecordUnmappableAsync(item.Message, BridgeMapResult.Unmapped($"staging the job threw {retryPoisoned.Error.GetType().Name}", item.Result.TypeName), retryPoisoned.Error, ct);
                    }
                    else if (single.Saved)
                    {
                        created++;
                        toAcknowledge.Add(item.Message);
                    }
                    else if (await InboxContainsAsync(item.InboxId, ct))
                    {
                        duplicates++;
                        toAcknowledge.Add(item.Message);
                    }
                    else
                    {
                        failed++;
                        _logger.LogWarning(
                            single.SaveError,
                            "Bridge listener {Listener} could not save message {MessageId}; it stays at the broker",
                            Name,
                            item.Message.MessageId);
                    }
                }
            }
        }

        var acknowledgeFailures = await AcknowledgeAsync(toAcknowledge);
        await RecordReceiveAsync(duplicates, unmapped, failed + acknowledgeFailures);

        return new BridgePollOutcome(messages.Count, created, duplicates, unmapped, failed, acknowledgeFailures);
    }

    private (BridgeMapResult Result, Exception? Error) Map(BridgeReceivedMessage message)
    {
        try
        {
            return (_mapper.Map(new BridgeInboundMessage(message.MessageId, message.Body, message.Attributes)), null);
        }
        catch (Exception ex)
        {
            // A mapper must not throw, but one that does must not stop the listener.
            return (BridgeMapResult.Unmapped($"mapper threw {ex.GetType().Name}"), ex);
        }
    }

    // No job exists for an unmappable message, so it becomes an issue of its own (§8.29). A mapper or staging step
    // that threw groups like every exception issue, by its type and top in-app frame. Without an exception (an unknown
    // type) the queue address is the identity: the type name a sender chose stays out of it, so any number of names
    // is one issue per queue. Identity only (§1.2): the reason the mapper gave (never the body), and for a mapper that
    // threw its exception type and stack frames, never the exception's message, which may quote the body.
    private Task RecordUnmappableAsync(BridgeReceivedMessage message, BridgeMapResult result, Exception? mapperError, CancellationToken ct) =>
        _errors.RecordAsync(
            new ErrorOccurrenceReport
            {
                Source = ErrorSource.Bridge,
                ErrorType = mapperError?.GetType().FullName ?? UnmappableErrorType,
                Culprit = _endpoint.Address,
                Message = result.Failure,
                Stack = mapperError?.StackTrace,
                TraceId = BridgeTrace.TraceId(message.TraceParent ?? message.Attributes.GetValueOrDefault(BridgeAttributeNames.TraceParent)),
            },
            ct);

    private async Task<CommitAttempt> TryCommitAsync(IReadOnlyList<Received> items, CancellationToken ct)
    {
        // The server context (§2.14), never the host's TContext: the mapper's Enqueue delegate stages the job on it through
        // a publisher that runs the same pipeline as Publisher, and the job, the inbox row and the counters save together.
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context;
        var now = _time.GetUtcNow().UtcDateTime;

        foreach (var item in items)
        {
            var mapped = item.Result.Message!;

            // The mapped traceparent attribute first: an envelope's (SNS) is only in the mapped attributes, and the
            // broker's own trace header (X-Ray's AWSTraceHeader on an SQS message) must not replace the sender's.
            var traceParent = mapped.Attributes.GetValueOrDefault(BridgeAttributeNames.TraceParent) ?? item.Message.TraceParent;

            using var activity = BridgeTrace.StartReceiveActivity(traceParent);
            Guid jobId;
            try
            {
                var parameters = new JobParameters { Queue = _options.Queue, Metadata = BuildMetadata(item.Message, mapped) };
                jobId = await item.Result.Enqueue!(new BridgeStagingPublisher(context, _configuration, _time, scope.ServiceProvider, parameters), parameters);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The scope (and whatever the delegate staged) is discarded; the caller retries without this message.
                return CommitAttempt.Poison(item, ex);
            }

            // The inbox row doubles as the queue page's record of the message: the job it became and its identity.
            context.Set<ReceivedMessage>().Add(new ReceivedMessage
            {
                Id = item.InboxId,
                Source = _options.Address,
                ReceivedAt = now,
                QueueId = _queueId,
                JobId = jobId,
                MessageId = Truncate(item.Message.MessageId, ReceivedMessageLimits.MessageId),
                TypeName = Truncate(item.Result.TypeName, ReceivedMessageLimits.TypeName),
                SentAt = item.Message.SentAt is { } sentAt ? DateTime.SpecifyKind(sentAt, DateTimeKind.Utc) : null,
            });
        }

        // In the save that creates the jobs, so the received count is exact; with the time each message waited in the
        // external queue, when the broker said when it was sent.
        var tier = BridgeQueueKeys.TierSuffix(now, _fineMinutes);
        var counters = items
            .Where(x => x.Message.SentAt is not null)
            .Select(x => BridgeQueueKeys.Sample(_queueId, BridgeQueueKeys.WaitHistogram, (now - DateTime.SpecifyKind(x.Message.SentAt!.Value, DateTimeKind.Utc)).TotalMilliseconds, tier))
            .Append(BridgeQueueKeys.Count(_queueId, BridgeQueueKeys.Received, items.Count, tier));
        context.Set<Counter>().AddRange(BridgeQueueKeys.Merge(counters));

        // Captured before the save, which flips the Added rows to Unchanged; dispatched after the commit, as a server task
        // that enqueues does (§6.3).
        var wake = NotificationDispatch.CapturePending(context);
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "Bridge listener {Listener} could not insert {Count} message(s) together", Name, items.Count);

            return CommitAttempt.NotSaved(ex);
        }

        // The enqueued meter for what this save committed: staging may have run more than once for a message (a batch
        // retried one at a time), so it is recorded here rather than at stage time.
        foreach (var job in context.ChangeTracker.Entries<Job>().Select(x => x.Entity))
        {
            WarpTelemetry.JobsEnqueued.Add(1, new KeyValuePair<string, object?>("queue", job.Queue), new KeyValuePair<string, object?>("kind", job.Kind == JobKind.Message ? "message" : "job"));
        }

        await NotificationDispatch.DispatchAsync(wake, _signals, _transport, CancellationToken.None);

        return CommitAttempt.Committed();
    }

    private Dictionary<string, object> BuildMetadata(BridgeReceivedMessage received, BridgeInboundMessage message)
    {
        var metadata = new Dictionary<string, object>(StringComparer.Ordinal);

        // A Warp sender's host metadata, restored under its own keys: before the source facts, so it cannot overwrite
        // them, and before the Metadata hook, so the host still can.
        foreach (var (name, value) in BridgeMetadataCarry.Unpack(message.Attributes.GetValueOrDefault(BridgeAttributeNames.WarpMetadata)))
        {
            metadata[name] = value;
        }

        foreach (var (name, value) in message.Attributes)
        {
            if (!string.Equals(name, BridgeAttributeNames.WarpMetadata, StringComparison.Ordinal))
            {
                metadata[BridgeMetadataKeys.AttributePrefix + name] = value;
            }
        }

        // The source facts, after the attribute copies so a sender cannot overwrite them.
        metadata[BridgeMetadataKeys.SourceKind] = _endpoint.Kind;
        metadata[BridgeMetadataKeys.SourceAddress] = _endpoint.Address;
        metadata[BridgeMetadataKeys.SourceMessageId] = received.MessageId;
        if (received.SentAt is { } sentAt)
        {
            metadata[BridgeMetadataKeys.SourceSentAt] = DateTime.SpecifyKind(sentAt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        }

        if (received.DeliveryAttempt is { } attempt)
        {
            metadata[BridgeMetadataKeys.SourceAttempt] = attempt;
        }

        if (message.Attributes.GetValueOrDefault(BridgeAttributeNames.WarpMessageId) is { } senderJobId)
        {
            metadata[BridgeMetadataKeys.SourceSenderJobId] = senderJobId;
        }

        if (message.Via is { } via)
        {
            metadata[BridgeMetadataKeys.SourceViaKind] = via.Kind;
            metadata[BridgeMetadataKeys.SourceViaAddress] = via.Address;
            metadata[BridgeMetadataKeys.SourceViaMessageId] = via.MessageId;
        }

        _options.MetadataHook?.Invoke(message, metadata);

        return metadata;
    }

    // The Bridges page's facts for a receive that returned messages, after the batch was acknowledged. Best
    // effort and never cancelled with the loop: a lost count must not cost a message. A message that could not be
    // saved, or whose acknowledge failed (it comes back, and past the inbox retention becomes a second job), counts as a
    // failed receive and marks the listener as failing rather than as having received.
    private async Task RecordReceiveAsync(int duplicates, int unmapped, int failed)
    {
        // The last-receive gauge is one shared Statistic row: written at most once per LastReceiveInterval (§6.2), and at
        // once after a failure was marked, so a listener that recovers stops showing as failing.
        var markReceive = failed == 0
            && (_errorSinceReceiveMark || _receiveMarkedAt is not { } markedAt || _time.GetElapsedTime(markedAt) >= BridgeListenerStats.LastReceiveInterval);
        var tier = BridgeQueueKeys.TierSuffix(_time.GetUtcNow().UtcDateTime, _fineMinutes);
        var counters = BridgeQueueKeys.Merge(
        [
            BridgeQueueKeys.Count(_queueId, BridgeQueueKeys.Duplicate, duplicates, tier),
            BridgeQueueKeys.Count(_queueId, BridgeQueueKeys.Unmapped, unmapped, tier),
            BridgeQueueKeys.Count(_queueId, BridgeQueueKeys.ReceiveFailed, failed, tier),
        ]).ToList();
        if (counters.Count == 0 && failed == 0 && !markReceive)
        {
            return;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            if (counters.Count > 0)
            {
                context.Set<Counter>().AddRange(counters);
                await context.SaveChangesAsync(CancellationToken.None);
            }

            if (failed > 0)
            {
                await BridgeListenerStats.MarkAsync(context, BridgeListenerStats.LastError(Name), _time.GetUtcNow().UtcDateTime, CancellationToken.None);
                _errorSinceReceiveMark = true;
            }
            else if (markReceive)
            {
                await BridgeListenerStats.MarkAsync(context, BridgeListenerStats.LastReceive(Name), _time.GetUtcNow().UtcDateTime, CancellationToken.None);
                _receiveMarkedAt = _time.GetTimestamp();
                _errorSinceReceiveMark = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bridge listener {Listener} could not record its receive counts", Name);
        }
    }

    private async Task RecordReceiveErrorAsync()
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            var now = _time.GetUtcNow().UtcDateTime;
            context.Set<Counter>().Add(BridgeQueueKeys.Count(_queueId, BridgeQueueKeys.ReceiveFailed, 1, BridgeQueueKeys.TierSuffix(now, _fineMinutes)));
            await context.SaveChangesAsync(CancellationToken.None);
            await BridgeListenerStats.MarkAsync(context, BridgeListenerStats.LastError(Name), now, CancellationToken.None);
            _errorSinceReceiveMark = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bridge listener {Listener} could not record its failed receive", Name);
        }
    }

    private async Task<bool> InboxContainsAsync(Guid inboxId, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IWarpServerContext>().Context
            .Set<ReceivedMessage>()
            .AsNoTracking()
            .Where(x => x.Id == inboxId)
            .AnyAsync(ct);
    }

    // After commit. Not cancelled with the loop: the jobs exist, and a message not acknowledged comes back as a
    // duplicate the inbox drops. Returns the number of messages not acknowledged.
    private async Task<int> AcknowledgeAsync(List<BridgeReceivedMessage> messages)
    {
        if (messages.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<BridgeAcknowledgeFailure> failures;
        try
        {
            failures = await _broker.AcknowledgeAsync(_options.Address, messages, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bridge listener {Listener} could not acknowledge {Count} committed message(s); they will be redelivered and dropped as duplicates", Name, messages.Count);

            return messages.Count;
        }

        foreach (var failure in failures)
        {
            _logger.LogWarning(
                "Bridge listener {Listener} could not acknowledge committed message {MessageId} ({Code}: {Reason}); it will be redelivered and dropped as a duplicate",
                Name,
                failure.MessageId,
                failure.Code,
                failure.Reason);
        }

        return failures.Count;
    }

    private sealed record Received(BridgeReceivedMessage Message, BridgeMapResult Result, Guid InboxId);

    // One commit attempt: saved, not saved (SaveError: a duplicate, or anything else), or one message's staging threw.
    private sealed record CommitAttempt(bool Saved, DbUpdateException? SaveError, (Received Item, Exception Error)? Poisoned)
    {
        public static CommitAttempt Committed() => new(Saved: true, SaveError: null, Poisoned: null);

        public static CommitAttempt NotSaved(DbUpdateException error) => new(Saved: false, error, Poisoned: null);

        public static CommitAttempt Poison(Received item, Exception error) => new(Saved: false, SaveError: null, (item, error));
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Truncate(string? value, int max) => value is { Length: > 0 } && value.Length > max ? value[..max] : value;
}
