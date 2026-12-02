using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Helper;

namespace Warp.Bridge.Sqs;

// One per listener, on every server. Receive → map → insert job + inbox row in one transaction → delete
// after commit. A message is deleted only once its job (or an earlier delivery's job) is committed; anything
// else stays in the queue and comes back after its visibility timeout, or goes to the queue's DLQ.
internal sealed class SqsListenerService<TContext> : WarpBackgroundService
    where TContext : DbContext
{
    private const string SentTimestampAttribute = "SentTimestamp";
    private const string ReceiveCountAttribute = "ApproximateReceiveCount";

    private readonly SqsListenerOptions _options;
    private readonly ISqsMessageMapper _mapper;
    private readonly IAmazonSQS _sqs;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<SqsListenerService<TContext>> _logger;

    public SqsListenerService(
        SqsListenerOptions options,
        IAmazonSQS sqs,
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<SqsListenerService<TContext>> logger)
    {
        _options = options;
        _mapper = options.Mapper!;
        _sqs = sqs;
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    public override string Name => _options.ResolvedName;

    internal async Task<SqsPollOutcome> PollOnceAsync(CancellationToken ct)
    {
        var response = await _sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = _options.QueueUrl,
                MaxNumberOfMessages = _options.MaxMessages,
                WaitTimeSeconds = _options.WaitTimeSeconds,
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = [SqsAttributeNames.AwsTraceHeader, SentTimestampAttribute, ReceiveCountAttribute],
            },
            ct);

        // SDK v4 returns null, not an empty list, for an empty receive.
        if (response.Messages is not { Count: > 0 } messages)
        {
            return SqsPollOutcome.Empty;
        }

        return await ProcessAsync(messages, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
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
                _logger.LogWarning(ex, "SQS listener {Listener} failed a receive; retrying in {Delay}", Name, _options.ErrorDelay);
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

    private async Task<SqsPollOutcome> ProcessAsync(List<Message> messages, CancellationToken ct)
    {
        var toCommit = new List<Received>(messages.Count);
        var toDelete = new List<Message>(messages.Count);
        var seen = new HashSet<Guid>();
        var unmapped = 0;
        var duplicates = 0;

        foreach (var message in messages)
        {
            var result = Map(message);
            if (!result.IsMapped)
            {
                unmapped++;
                _logger.LogWarning(
                    "SQS listener {Listener} left message {MessageId} in the queue for redrive: {Reason}",
                    Name,
                    message.MessageId,
                    result.Failure);
                continue;
            }

            var mapped = result.Message!;
            var key = mapped.DeduplicationKey
                ?? (mapped.Attributes.TryGetValue(SqsAttributeNames.WarpMessageId, out var warpMessageId) ? warpMessageId : null)
                ?? message.MessageId;
            var inboxId = SqsInboxId.Create(_options.QueueUrl, key);

            // The same key twice in one receive: EF would refuse to track two inbox rows with one id.
            if (!seen.Add(inboxId))
            {
                duplicates++;
                toDelete.Add(message);
                continue;
            }

            toCommit.Add(new Received(message, result, inboxId));
        }

        var created = 0;
        var failed = 0;
        if (toCommit.Count > 0)
        {
            if (await TryCommitAsync(toCommit, ct))
            {
                created = toCommit.Count;
                toDelete.AddRange(toCommit.Select(x => x.Message));
            }
            else
            {
                // A duplicate fails the whole batch; one at a time tells the duplicates from the new ones.
                foreach (var item in toCommit)
                {
                    if (toCommit.Count > 1 && await TryCommitAsync([item], ct))
                    {
                        created++;
                        toDelete.Add(item.Message);
                    }
                    else if (await InboxContainsAsync(item.InboxId, ct))
                    {
                        duplicates++;
                        toDelete.Add(item.Message);
                    }
                    else
                    {
                        failed++;
                        _logger.LogWarning(
                            "SQS listener {Listener} could not save message {MessageId}; it stays in the queue",
                            Name,
                            item.Message.MessageId);
                    }
                }
            }
        }

        var deleteFailures = await DeleteAsync(toDelete);

        return new SqsPollOutcome(messages.Count, created, duplicates, unmapped, failed, deleteFailures);
    }

    private SqsMapResult Map(Message message)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (message.MessageAttributes is { } messageAttributes)
        {
            foreach (var (name, value) in messageAttributes)
            {
                if (value.StringValue is { } stringValue)
                {
                    attributes[name] = stringValue;
                }
            }
        }

        try
        {
            return _mapper.Map(new SqsInboundMessage(message.MessageId, message.Body ?? string.Empty, attributes));
        }
        catch (Exception ex)
        {
            // A mapper must not throw, but one that does must not stop the queue.
            return SqsMapResult.Unmapped($"mapper threw {ex.GetType().Name}");
        }
    }

    private async Task<bool> TryCommitAsync(IReadOnlyList<Received> items, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisherFactory<TContext>>().Create(context);
        var now = _time.GetUtcNow().UtcDateTime;

        foreach (var item in items)
        {
            var mapped = item.Result.Message!;
            var awsTraceHeader = item.Message.Attributes?.GetValueOrDefault(SqsAttributeNames.AwsTraceHeader);
            var traceParent = mapped.Attributes.GetValueOrDefault(SqsAttributeNames.TraceParent);

            using var activity = SqsTraceContext.StartReceiveActivity(traceParent, awsTraceHeader);
            await item.Result.Enqueue!(publisher, new JobParameters
            {
                Queue = _options.Queue,
                Metadata = BuildMetadata(item.Message, mapped),
            });

            context.Set<ReceivedMessage>().Add(new ReceivedMessage
            {
                Id = item.InboxId,
                Source = _options.QueueUrl,
                ReceivedAt = now,
            });
        }

        try
        {
            await publisher.SaveChangesAsync(ct);

            return true;
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "SQS listener {Listener} could not insert {Count} message(s) together", Name, items.Count);

            return false;
        }
    }

    private Dictionary<string, object> BuildMetadata(Message received, SqsInboundMessage message)
    {
        var metadata = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in message.Attributes)
        {
            metadata[SqsAttributeNames.MetadataPrefix + name] = value;
        }

        // The source facts, after the attribute copies so a sender cannot overwrite them.
        metadata[SqsMetadataKeys.SourceQueueUrl] = _options.QueueUrl;
        metadata[SqsMetadataKeys.MessageId] = received.MessageId;
        AddIfPresent(metadata, SqsMetadataKeys.SnsMessageId, message.SnsMessageId);
        AddIfPresent(metadata, SqsMetadataKeys.SnsTopicArn, message.SnsTopicArn);
        AddIfPresent(metadata, SqsMetadataKeys.SenderWarpMessageId, message.Attributes.GetValueOrDefault(SqsAttributeNames.WarpMessageId));
        if (received.Attributes?.GetValueOrDefault(SentTimestampAttribute) is { } sent
            && long.TryParse(sent, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var sentMs))
        {
            metadata[SqsMetadataKeys.SentTimestamp] = DateTimeOffset.FromUnixTimeMilliseconds(sentMs).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (received.Attributes?.GetValueOrDefault(ReceiveCountAttribute) is { } count
            && int.TryParse(count, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var receiveCount))
        {
            metadata[SqsMetadataKeys.ReceiveCount] = receiveCount;
        }

        _options.MetadataHook?.Invoke(message, metadata);

        return metadata;
    }

    private static void AddIfPresent(Dictionary<string, object> metadata, string key, string? value)
    {
        if (value is not null)
        {
            metadata[key] = value;
        }
    }

    private async Task<bool> InboxContainsAsync(Guid inboxId, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<TContext>()
            .Set<ReceivedMessage>()
            .AsNoTracking()
            .Where(x => x.Id == inboxId)
            .AnyAsync(ct);
    }

    // After commit. Not cancelled with the loop: the jobs exist, and a message not deleted comes back as a
    // duplicate the inbox drops. Returns the number of messages not deleted.
    private async Task<int> DeleteAsync(List<Message> messages)
    {
        if (messages.Count == 0)
        {
            return 0;
        }

        DeleteMessageBatchResponse response;
        try
        {
            response = await _sqs.DeleteMessageBatchAsync(
                new DeleteMessageBatchRequest
                {
                    QueueUrl = _options.QueueUrl,
                    Entries =
                    [
                        .. messages.Select((x, i) =>
                            new DeleteMessageBatchRequestEntry
                            {
                                Id = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                ReceiptHandle = x.ReceiptHandle,
                            }),
                    ],
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SQS listener {Listener} could not delete {Count} committed message(s); they will be redelivered and dropped as duplicates", Name, messages.Count);

            return messages.Count;
        }

        var failures = response.Failed ?? [];
        foreach (var failure in failures)
        {
            _logger.LogWarning(
                "SQS listener {Listener} could not delete a committed message ({Code}: {Reason}); it will be redelivered and dropped as a duplicate",
                Name,
                failure.Code,
                failure.Message);
        }

        return failures.Count;
    }

    private sealed record Received(Message Message, SqsMapResult Result, Guid InboxId);
}
