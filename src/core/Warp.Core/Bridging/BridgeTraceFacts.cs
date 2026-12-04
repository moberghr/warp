using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Handlers;
using Warp.Core.Models;

namespace Warp.Core.Bridging;

// The bridge facts of a trace's jobs, for the trace views (§8.28: existing rows only). A second read beside the
// trace's own job query, on the same TraceId index, narrowed to rows whose metadata names a bridge key, so a
// trace without bridge jobs costs one empty read and the job queries themselves stay as they were.
internal static class BridgeTraceFacts
{
    private const string SourcePattern = "%\"" + BridgeMetadataKeys.SourceKind + "\"%";
    private const string TargetPattern = "%\"" + BridgeMetadataKeys.TargetKind + "\"%";

    // Fixed namespace for the synthetic broker span ids: one per job, stable across reads.
    private const string BrokerSpanNamespace = "warp-trace-broker";

    public static async Task<Dictionary<Guid, BridgeJobFacts.Facts>> ReadAsync(DbContext context, Guid traceId, int max, CancellationToken ct)
    {
        var rows = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.TraceId == traceId)
            .Where(x => x.Metadata != null)
            .Where(x => EF.Functions.Like(x.Metadata!, SourcePattern) || EF.Functions.Like(x.Metadata!, TargetPattern))
            .OrderBy(x => x.CreateTime)
            .Take(max)
            .Select(x => new { x.Id, x.Metadata, x.CreateTime })
            .ToListAsync(ct);

        return rows.ToDictionary(
            x => x.Id,
            x =>
            {
                var metadata = MetadataSerializer.Deserialize(x.Metadata);

                return new BridgeJobFacts.Facts(BridgeJobFacts.ReadSource(metadata, x.CreateTime), BridgeJobFacts.ReadTarget(metadata));
            });
    }

    // The id of the broker span drawn for a job's source or target; never a job id.
    public static Guid BrokerSpanId(Guid jobId) => BridgeInboxId.Create(BrokerSpanNamespace, jobId.ToString("N"));

    public static void Apply(TraceJobModel job, Dictionary<Guid, BridgeJobFacts.Facts> facts)
    {
        if (facts.TryGetValue(job.Id, out var found))
        {
            job.BridgeSource = found.Source;
            job.BridgeTarget = found.Target;
        }
    }
}
