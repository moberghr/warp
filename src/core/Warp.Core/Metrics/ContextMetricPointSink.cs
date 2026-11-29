using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;

namespace Warp.Core.Metrics;

/// <summary>
/// Writes metric points on the Warp context (§2.14) — the sink of an <c>AddWarp</c>-only process, like the
/// adapter, endpoint and client flushers. <c>IWarpContext</c> falls back to the host's <c>TContext</c> when no
/// provider supports it (an application's tests on EF in-memory or SQLite). A Warp server replaces it with the
/// server context sink.
/// </summary>
internal sealed class ContextMetricPointSink : IMetricPointSink
{
    private readonly DbContext _context;

    public ContextMetricPointSink(IWarpContext context) => _context = context.Context;

    public Task WritePointsAsync(IReadOnlyList<MetricPoint> points, CancellationToken ct)
        => MetricSinkWriter.WritePointsAsync(_context, points, ct);

    public Task UpsertInstrumentsAsync(IReadOnlyList<MetricInstrument> rows, CancellationToken ct)
        => MetricSinkWriter.UpsertInstrumentsAsync(_context, rows, ct);
}
