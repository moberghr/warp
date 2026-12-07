using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Buffering;
using Warp.Core.Data.Entities;

namespace Warp.Core.Bridging;

// Writes the send samples as BridgeQueueKeys counters and SentMessage rows on Warp's own context, one save per batch, and
// keeps each target's identity row fresh (at most hourly per target) so a dashboard-only process lists the queues sent to.
internal sealed class BridgeSendStatsFlusher : DrainService<BridgeSendSample>
{
    private readonly BridgeSendRecorder _recorder;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly WarpConfiguration _configuration;
    private readonly ILogger<BridgeSendStatsFlusher> _logger;
    private readonly Dictionary<(string Kind, string Address), long> _registeredAt = [];

    public BridgeSendStatsFlusher(BridgeSendRecorder recorder, IServiceScopeFactory scopes, TimeProvider time, IOptions<WarpConfiguration> configuration, ILogger<BridgeSendStatsFlusher> logger)
    {
        _recorder = recorder;
        _scopes = scopes;
        _time = time;
        _configuration = configuration.Value;
        _logger = logger;
    }

    protected override ChannelReader<BridgeSendSample> Reader => _recorder.Reader;

    protected override int BatchSize => 500;

    protected override TimeSpan ShutdownDrainBudget => TimeSpan.FromSeconds(5);

    // Under a steady send rate each flush would otherwise hold only the samples that arrived during the
    // previous save; a short window lets one save (one command, one commit) carry many sends. The Queues
    // page's sent counts lag by at most this much.
    protected override TimeSpan BatchWindow => TimeSpan.FromMilliseconds(250);

    protected override TimeProvider Clock => _time;

    protected override void CompleteWriting() => _recorder.Complete();

    protected override async Task FlushAsync(List<BridgeSendSample> batch, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            context.Set<Counter>().AddRange(BridgeQueueKeys.Merge(batch.SelectMany(x => Counters(x, _configuration.FineResolutionMinutes))));

            // The queue page's sent list, in the same save: successful sends only (a failed one is the job's failure).
            context.Set<SentMessage>().AddRange(batch
                .Where(x => x.Succeeded)
                .Select(SentRow));
            await context.SaveChangesAsync(cancellationToken);

            foreach (var target in batch.Select(x => (x.Kind, x.Address)).Distinct())
            {
                await RegisterAsync(context, target, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not record {Count} bridge send sample(s); the Queues page misses them", batch.Count);
        }
    }

    internal static IEnumerable<Counter> Counters(BridgeSendSample sample, int fineMinutes)
    {
        var queueId = BridgeQueueKeys.QueueId(sample.Kind, sample.Address);
        var tier = BridgeQueueKeys.TierSuffix(sample.At, fineMinutes);

        yield return BridgeQueueKeys.Count(queueId, sample.Succeeded ? BridgeQueueKeys.Sent : BridgeQueueKeys.SendFailed, 1, tier);
        yield return BridgeQueueKeys.Sample(queueId, BridgeQueueKeys.SendHistogram, sample.DurationMs, tier);
    }

    internal static SentMessage SentRow(BridgeSendSample sample) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            QueueId = BridgeQueueKeys.QueueId(sample.Kind, sample.Address),
            SentAt = sample.At,
            JobId = sample.JobId,
            MessageId = Truncate(sample.MessageId, ReceivedMessageLimits.MessageId),
            TypeName = Truncate(sample.TypeName, ReceivedMessageLimits.TypeName),
            DurationMs = (int)Math.Round(Math.Clamp(sample.DurationMs, 0, int.MaxValue)),
        };

    private static string? Truncate(string? value, int max) => value is not null && value.Length > max ? value[..max] : value;

    private async Task RegisterAsync(DbContext context, (string Kind, string Address) target, CancellationToken ct)
    {
        if (_registeredAt.TryGetValue(target, out var at) && _time.GetElapsedTime(at) < BridgeListenerStats.RegistrationInterval)
        {
            return;
        }

        var key = BridgeListenerStats.SendIdentity(target.Kind, target.Address);
        if (key.Length <= BridgeListenerStats.MaxKeyLength)
        {
            await BridgeListenerStats.MarkAsync(context, key, _time.GetUtcNow().UtcDateTime, ct);
        }

        _registeredAt[target] = _time.GetTimestamp();
    }
}
