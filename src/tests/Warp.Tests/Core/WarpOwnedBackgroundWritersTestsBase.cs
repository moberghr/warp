using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Enums;
using Warp.Core.Metrics;
using Warp.Core.Services;
using Warp.Core.Slo;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Core;

/// <summary>
/// #376, rule 2.14: in an <c>AddWarp</c>-only process the background writers (the adapter, endpoint and
/// client-event flushers, the metric sink, the application heartbeat, the adapter rate limiter and the SLO and
/// metric-board seeders) write on Warp's own context, not the application's. The application's context carries a
/// command interceptor; none of these writes may reach it. The dropped-record reporter's case lives in
/// <c>DroppedRecordReporterTestsBase</c> (its counters are process-global, so it runs in that serialized collection).
/// </summary>
[GenerateDatabaseTests]
public abstract class WarpOwnedBackgroundWritersTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected WarpOwnedBackgroundWritersTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // StopAsync on a flusher that never started drains what is buffered (DrainService's shutdown drain), which is
    // one FlushAsync without a timer.
    [TimedFact]
    public async Task AdapterCallFlusher_AddWarpOnlyHost_WritesOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture);
        var recorder = new DbAdapterCallRecorder();
        recorder.Record(new AdapterCallRecord
        {
            AdapterName = "vendor",
            Operation = "GetOrders",
            Timestamp = DateTime.UtcNow,
            DurationMs = 1,
            Attempts = 1,
            Outcome = AdapterCallOutcome.Success,
            MachineName = "test-host",
        });
        var flusher = ActivatorUtilities.CreateInstance<AdapterCallFlusher<TestContext>>(host.Services, recorder, new AdapterRegistry());

        await flusher.StopAsync(Ct);

        var rows = await _fixture.CreateContext().Set<AdapterCallLog>().CountAsync(x => x.AdapterName == "vendor", Ct);
        rows.ShouldBe(1);
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task EndpointCallFlusher_AddWarpOnlyHost_WritesOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture);
        var recorder = new DbEndpointCallRecorder();
        recorder.Record(new EndpointCallRecord
        {
            Method = "GET",
            RouteTemplate = "/orders/{id}",
            Operation = "Probe",
            Timestamp = DateTime.UtcNow,
            DurationMs = 1,
            Outcome = AdapterCallOutcome.Success,
            MachineName = "test-host",
        });
        var flusher = ActivatorUtilities.CreateInstance<EndpointCallFlusher<TestContext>>(host.Services, recorder);

        await flusher.StopAsync(Ct);

        var rows = await _fixture.CreateContext().Set<EndpointCallLog>().CountAsync(Ct);
        rows.ShouldBe(1);
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task ClientEventFlusher_AddWarpOnlyHost_WritesOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture);
        var recorder = new DbClientEventRecorder(16);
        recorder.Record(new ClientEventRecord
        {
            Application = "shop",
            Type = ClientEventType.Error,
            Name = "TypeError",
            Message = "boom",
            Timestamp = DateTime.UtcNow,
        });
        var flusher = ActivatorUtilities.CreateInstance<ClientEventFlusher<TestContext>>(host.Services, recorder, new ClientEventCardinality(200, 200, 200));

        await flusher.StopAsync(Ct);

        var rows = await _fixture.CreateContext().Set<ClientEventLog>().CountAsync(Ct);
        rows.ShouldBe(1);
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task MetricPointSink_AddWarpOnlyHost_WritesOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture, x => x.AddMetrics(y => y.CollectMeter("shop")));
        await using var scope = host.Services.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IMetricPointSink>();

        await sink.WritePointsAsync(
            [
                new MetricPoint
                {
                    Instrument = "orders.placed",
                    Tags = string.Empty,
                    Tier = MetricTier.Fine,
                    BucketStart = DateTime.UtcNow.Date,
                    Count = 1,
                    Sum = 1,
                },
            ],
            Ct);

        var rows = await _fixture.CreateContext().Set<MetricPoint>().CountAsync(Ct);
        rows.ShouldBe(1);
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    // Registration and its probe both run on the Warp context: the probe checks the connection the writes use.
    [TimedFact]
    public async Task ApplicationHeartbeatHost_AddWarpOnlyHost_RegistersOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture, x => x.ApplicationName = "publisher");
        var heartbeat = ActivatorUtilities.CreateInstance<ApplicationHeartbeatHost<TestContext>>(host.Services);

        await heartbeat.StartAsync(Ct);
        try
        {
            var instance = await _fixture.CreateContext().Set<ApplicationInstance>().AsNoTracking().SingleAsync(Ct);
            instance.ApplicationName.ShouldBe("publisher");
            host.ApplicationCommands.Count.ShouldBe(0);
        }
        finally
        {
            await heartbeat.StopAsync(CancellationToken.None);
        }

        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task AdapterRateLimiter_AddWarpOnlyHost_LeasesOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture, x => x.AddAdapters());
        var limiter = ActivatorUtilities.CreateInstance<AdapterRateLimiter<TestContext>>(host.Services);

        await limiter.AcquireAsync("vendor", 10, 60, AdapterRateLimitOverflow.FailFast, TimeSpan.Zero, Ct);

        var bucket = await _fixture.CreateContext().Set<RateLimitBucket>().AsNoTracking().SingleAsync(Ct);
        bucket.Name.ShouldBe(AdapterSharedPolicy.BucketKey("vendor"));
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task SloSeeder_AddWarpOnlyHost_SeedsOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture, x => x.AddSlo(y => y.AddMetricThreshold("5xx", "http.server.request.duration", 0, tagFilter: "status=5*")));
        var seeder = ActivatorUtilities.CreateInstance<SloSeeder<TestContext>>(host.Services);

        await seeder.StartAsync(Ct);

        var row = await _fixture.CreateContext().Set<SloDefinition>().AsNoTracking().SingleAsync(Ct);
        row.Name.ShouldBe("5xx");
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedFact]
    public async Task MetricBoardSeeder_AddWarpOnlyHost_SeedsOnTheWarpContext()
    {
        await using var host = AddWarpOnlyTestHost.Build(_fixture, x => x.AddMetricBoard("ops", _ => { }));
        var seeder = ActivatorUtilities.CreateInstance<MetricBoardSeeder<TestContext>>(host.Services);

        await seeder.StartAsync(Ct);
        seeder.Dispose();

        var board = await _fixture.CreateContext().Set<MetricBoard>().AsNoTracking().SingleAsync(x => x.Name == "ops", Ct);
        board.Name.ShouldBe("ops");
        host.ApplicationCommands.Count.ShouldBe(0);
    }
}
