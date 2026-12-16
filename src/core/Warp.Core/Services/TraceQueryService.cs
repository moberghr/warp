using Microsoft.EntityFrameworkCore;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Reads a single trace as a unified set of spans (§8.28), unioned from the rows Warp already persists —
/// <see cref="ClientEventLog"/> (browser request), <see cref="EndpointCallLog"/> (server request),
/// <see cref="Job"/> (jobs, tree via <c>SpawnedByJobId</c>), and <see cref="AdapterCallLog"/> (outbound calls).
/// Each is already a span; there is no separate span store. Registered by <c>AddWarp</c>, so any process
/// (dashboard/publisher-only) resolves it.
/// </summary>
public interface ITraceQueryService
{
    Task<TraceOverviewModel?> GetTrace(Guid traceId, CancellationToken ct);
}

public sealed class TraceQueryService<TContext> : ITraceQueryService
    where TContext : DbContext
{
    // A trace's rows are unbounded (a batch/message fans out to N children sharing one TraceId). Cap each
    // source so a huge fan-out can't load thousands of rows or overwhelm the waterfall render; surface the
    // cap via IsTruncated (the sagas/endpoint-recent-calls pattern) rather than silently dropping.
    private const int MaxSpansPerSource = 500;

    private readonly DbContext _context;

    public TraceQueryService(TContext context)
        : this((DbContext)context)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal TraceQueryService(DbContext context) => _context = context;

    public async Task<TraceOverviewModel?> GetTrace(Guid traceId, CancellationToken ct)
    {
        var spans = new List<TraceSpanModel>();
        var truncated = false;

        var clients = await _context.Set<ClientEventLog>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceId)
            .Where(x => x.Type == ClientEventType.Request) // an error's trace id is a guess by time, not part of the trace
            .OrderBy(x => x.Timestamp)
            .Take(MaxSpansPerSource + 1)
            .Select(x => new { x.Id, x.Type, x.Name, x.Url, x.Value, x.Timestamp })
            .ToListAsync(ct);
        truncated |= Trim(clients);
        foreach (var c in clients)
        {
            spans.Add(new TraceSpanModel
            {
                Source = "client",
                Id = c.Id,
                Name = c.Name ?? c.Url ?? "request",
                StartTime = c.Timestamp,
                DurationMs = c.Value,
                Status = c.Type.ToString(),
                IsError = c.Type == ClientEventType.Error,
            });
        }

        var endpoints = await _context.Set<EndpointCallLog>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceId)
            .OrderBy(x => x.Timestamp)
            .Take(MaxSpansPerSource + 1)
            .Select(x => new { x.Id, x.Method, x.RouteTemplate, x.Outcome, x.DurationMs, x.Timestamp })
            .ToListAsync(ct);
        truncated |= Trim(endpoints);
        foreach (var e in endpoints)
        {
            spans.Add(new TraceSpanModel
            {
                Source = "endpoint",
                Id = e.Id,
                Name = $"{e.Method} {e.RouteTemplate}",
                StartTime = e.Timestamp,
                DurationMs = e.DurationMs,
                Status = e.Outcome.ToString(),
                IsError = e.Outcome != AdapterCallOutcome.Success,
            });
        }

        var jobs = await _context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceId)
            .OrderBy(x => x.CreateTime)
            .Take(MaxSpansPerSource + 1)
            .Select(x => new { x.Id, x.Type, x.CurrentState, x.SpawnedByJobId, x.CreateTime })
            .ToListAsync(ct);
        truncated |= Trim(jobs);

        // The Job row has no execution-duration column, but the worker already persists it: each terminal JobLog
        // (Completed/Failed/Cancelled) carries the handler's DurationMs at its Timestamp. Two-step fetch (job ids
        // → their duration-bearing logs, §5.2) gives a real bar per job — start = terminal timestamp − duration
        // — so a job nests correctly over the adapter calls it made. Falls back to the CreateTime marker when the
        // logs have aged out (retention) or the job hasn't finished. Retries: the latest execution wins.
        var jobIds = jobs.ConvertAll(x => x.Id);
        var executions = await _context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => jobIds.Contains(x.JobId))
            .Where(x => x.DurationMs != null)
            .Select(x => new { x.JobId, x.Timestamp, x.DurationMs })
            .ToListAsync(ct);
        var latestExecutionByJob = executions
            .GroupBy(x => x.JobId)
            .ToDictionary(x => x.Key, x => x.MaxBy(y => y.Timestamp)!);

        // Bridge facts (#441): a received job waited in an external queue, a send job ended in one. Both are drawn
        // as broker spans read from the job's own metadata, still no span store (§8.28).
        var bridgeFacts = await BridgeTraceFacts.ReadAsync(_context, traceId, MaxSpansPerSource + 1, ct);
        var jobSpans = new List<TraceSpanModel>(jobs.Count);
        foreach (var j in jobs)
        {
            var execution = latestExecutionByJob.GetValueOrDefault(j.Id);
            var duration = execution?.DurationMs;
            var source = bridgeFacts.GetValueOrDefault(j.Id)?.Source;

            jobSpans.Add(new TraceSpanModel
            {
                Source = "job",
                Id = j.Id,
                Name = j.Type ?? "job",
                StartTime = execution is null ? j.CreateTime : execution.Timestamp.AddMilliseconds(-execution.DurationMs!.Value),
                DurationMs = duration,
                Status = j.CurrentState.ToString(),
                IsError = j.CurrentState == State.Failed,
                ParentId = j.SpawnedByJobId ?? (source is null ? null : BridgeTraceFacts.BrokerSpanId(j.Id)),
            });
        }

        var brokerSpans = BrokerSpans(jobs.ConvertAll(x => (x.Id, x.CreateTime)), jobSpans, bridgeFacts);
        spans.AddRange(jobSpans);
        spans.AddRange(brokerSpans);

        // AdapterCallLog stores the trace id as the 32-hex string, not a Guid.
        var traceHex = traceId.ToString("N");
        var adapters = await _context.Set<AdapterCallLog>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceHex)
            .OrderBy(x => x.Timestamp)
            .Take(MaxSpansPerSource + 1)
            .Select(x => new { x.Id, x.AdapterName, x.Operation, x.Outcome, x.DurationMs, x.Timestamp })
            .ToListAsync(ct);
        truncated |= Trim(adapters);
        foreach (var a in adapters)
        {
            spans.Add(new TraceSpanModel
            {
                Source = "adapter",
                Id = a.Id,
                Name = $"{a.AdapterName}.{a.Operation}",
                StartTime = a.Timestamp,
                DurationMs = a.DurationMs,
                Status = a.Outcome.ToString(),
                IsError = a.Outcome != AdapterCallOutcome.Success,
            });
        }

        if (spans.Count == 0)
        {
            return null;
        }

        return new TraceOverviewModel
        {
            TraceId = traceId,
            Spans = [.. spans.OrderBy(x => x.StartTime)],
            ClientCount = clients.Count,
            EndpointCount = endpoints.Count,
            JobCount = jobs.Count,
            AdapterCount = adapters.Count,
            BrokerCount = brokerSpans.Count,
            ErrorCount = spans.Count(x => x.IsError),
            IsTruncated = truncated,
        };
    }

    // A received job's queue span runs from the broker's sent time to the job's creation (the wait in the queue)
    // and hangs under the sender's job when that job is in this trace; without one (a foreign producer) the queue
    // is the trace's origin. A send job whose message no job in this trace received gets its target as a leaf.
    private static List<TraceSpanModel> BrokerSpans(
        List<(Guid Id, DateTime CreateTime)> jobs,
        List<TraceSpanModel> jobSpans,
        Dictionary<Guid, BridgeJobFacts.Facts> facts)
    {
        var inTrace = jobSpans.ToDictionary(x => x.Id);
        var received = new HashSet<Guid>();
        var brokerSpans = new List<TraceSpanModel>();

        foreach (var (id, createTime) in jobs)
        {
            if (facts.GetValueOrDefault(id)?.Source is not { } source)
            {
                continue;
            }

            var sender = source.SenderJobId is { } senderId && inTrace.ContainsKey(senderId) ? senderId : (Guid?)null;
            if (sender is { } s)
            {
                received.Add(s);
            }

            brokerSpans.Add(new TraceSpanModel
            {
                Source = "broker",
                Id = BridgeTraceFacts.BrokerSpanId(id),
                Name = source.Address,
                BrokerKind = source.Kind,
                BrokerViaKind = source.ViaKind,
                BrokerViaAddress = source.ViaAddress,
                StartTime = source.SentAt ?? createTime,
                DurationMs = source.WaitMs,
                Status = "Received",
                ParentId = sender,
            });
        }

        foreach (var (id, _) in jobs)
        {
            if (received.Contains(id) || facts.GetValueOrDefault(id)?.Target is not { } target)
            {
                continue;
            }

            var job = inTrace[id];
            brokerSpans.Add(new TraceSpanModel
            {
                Source = "broker",
                Id = BridgeTraceFacts.BrokerSpanId(id),
                Name = target.Address,
                BrokerKind = target.Kind,
                StartTime = job.StartTime.AddMilliseconds(job.DurationMs ?? 0),
                Status = target.MessageId is null ? "NotSent" : "Sent",
                ParentId = id,
            });
        }

        return brokerSpans;
    }

    private static bool Trim<T>(List<T> rows)
    {
        if (rows.Count <= MaxSpansPerSource)
        {
            return false;
        }

        rows.RemoveRange(MaxSpansPerSource, rows.Count - MaxSpansPerSource);

        return true;
    }
}
