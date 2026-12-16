using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Observability;
using Warp.Core.Services;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;
using Warp.Http.ClientObservability;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// Keyless frontends (§8.27) on the real database: the stored value of an unnamed one, and the counts of refused requests
/// from the endpoint's memory to the setup read.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientFrontendTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 10, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    protected ClientFrontendTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task MapWarpClientObservability_NothingElseConfigured_RecordsAnEventFromItsOwnPage()
    {
        // The whole documented setup: AddWarp, one Map call, and what the script sends from a page of this app.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        AddWarpOnlyTestHost.AddTo(builder.Services, _fixture, new AddWarpOnlyTestHost.CommandRecorder());
        await using var app = builder.Build();
        app.MapWarpClientObservability();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(Ct);
        using var client = app.GetDashboardTestClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/warp/ingest")
        {
            Content = JsonContent.Create(new { app = "shop-web", events = new[] { new { type = "error", name = "TypeError", message = "boom" } } }),
        };
        request.Headers.Add("Origin", "http://localhost");

        (await client.SendAsync(request, Ct)).EnsureSuccessStatusCode();
        (await client.GetStringAsync("/warp/ingest/client.js", Ct)).ShouldContain("data-app");
        (await client.GetStringAsync("/warp/api/addons", Ct)).ShouldContain("\"client\":true");

        // The background flusher writes the row; a stop would cancel a flush that has already begun.
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        ClientEventLog? row;
        while ((row = await _fixture.CreateContext().Set<ClientEventLog>().AsNoTracking().SingleOrDefaultAsync(Ct)) is null)
        {
            await poll.WaitForNextTickAsync(Ct);
        }

        row.Application.ShouldBe("shop-web");
        row.Name.ShouldBe("TypeError");
    }

    [TimedFact]
    public async Task UnnamedFrontendWithAPort_ListedByTheClientPage_FindsItsEvents()
    {
        const string application = "~shop.test~8443";
        await SeedEventsAsync(application, "shop-web");
        var context = _fixture.CreateContext();
        context.Set<Counter>().AddRange(ClientEventKeys.Build(ClientEventType.Log, "info", null, application, "2026-12-16-12"));
        await context.SaveChangesAsync(Ct);
        await using var host = Build();
        await using var dashboard = await StartDashboardAsync(host);
        using var client = dashboard.GetDashboardTestClient();

        // The list comes from the counter keys, the filter runs on the rows: both must hold the same value.
        var listed = (await client.GetFromJsonAsync<string[]>("/warp/api/client/applications", Ct)).ShouldHaveSingleItem();
        var events = await client.GetStringAsync($"/warp/api/client/events?application={Uri.EscapeDataString(listed)}", Ct);

        listed.ShouldBe(application);
        events.ShouldContain(application);
        events.ShouldNotContain("shop-web");
    }

    [TimedFact]
    public async Task Flush_DatabaseRefuses_KeepsTheCounts()
    {
        await using var host = Build();
        var rejections = host.Services.GetRequiredService<ClientIngestRejections>();
        rejections.Track(ClientIngestRejection.OriginNotAllowed, "https://other.test");
        var failing = ActivatorUtilities.CreateInstance<ClientIngestRejectionFlusher<TestContext>>(host.Services, new BrokenScopeFactory());

        await failing.FlushAsync(Ct);

        rejections.Drain().ShouldHaveSingleItem().Value.ShouldBe(1);
    }

    [TimedFact]
    public async Task Flush_AnHourAfterARefusedFlush_WritesTheHourOfTheRefusal()
    {
        await using var host = Build();
        host.Services.GetRequiredService<ClientIngestRejections>().Track(ClientIngestRejection.OriginNotAllowed, "https://other.test");
        await ActivatorUtilities.CreateInstance<ClientIngestRejectionFlusher<TestContext>>(host.Services, new BrokenScopeFactory()).FlushAsync(Ct);
        _time.Advance(TimeSpan.FromHours(1));

        await Flusher(host).FlushAsync(Ct);

        var key = (await _fixture.CreateContext().Set<Counter>().AsNoTracking().Select(x => x.Key).ToListAsync(Ct)).ShouldHaveSingleItem();
        key.ShouldBe(ClientIngestRejectionKeys.Build(ClientIngestRejection.OriginNotAllowed, "https://other.test", Now));
    }

    [TimedFact]
    public async Task CounterAggregator_NameSentInTwoCases_FoldsIntoOneApplication()
    {
        // SQL Server compares keys ignoring case: two spellings of one key were one row to it and failed the fold.
        await using var host = Build();
        var frontends = host.Services.GetRequiredService<ClientFrontends>();
        var context = _fixture.CreateContext();
        foreach (var app in new[] { "Shop-Web", "shop-web" })
        {
            frontends.TryResolve(app, "https://code.test", claim: true, out var application, out _).ShouldBeTrue();
            context.Set<Counter>().AddRange(ClientEventKeys.Build(ClientEventType.Log, "info", null, application, "2026-12-16-12"));
        }

        await context.SaveChangesAsync(Ct);

        await TestTasks.CreateCounterAggregator(_fixture.CreateContext()).ExecuteAsync(Ct);

        var keys = await _fixture.CreateContext().Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(ClientEventKeys.AppPrefix))
            .Select(x => x.Key)
            .ToListAsync(Ct);
        keys.ShouldNotBeEmpty();
        keys.ShouldAllBe(x => x.Contains(":shop-web:"));
    }

    [TimedFact]
    public async Task CounterAggregator_KeyNameAndDataAppInAnotherCase_FoldIntoOneApplication()
    {
        // A host moving from AddIngestKey("Shop-Web", …) to data-app="shop-web": the page's events stay where the key's are.
#pragma warning disable CS0618 // Keys keep working until they are removed.
        await using var host = Build(x => x.AddIngestKey("Shop-Web", "pk_test"));
#pragma warning restore CS0618
        host.Services.GetRequiredService<ClientFrontends>().TryResolve("shop-web", "https://code.test", claim: true, out var application, out _).ShouldBeTrue();
        var context = _fixture.CreateContext();
        context.Set<Counter>().AddRange(ClientEventKeys.Build(ClientEventType.Log, "info", null, "Shop-Web", "2026-12-16-12"));
        context.Set<Counter>().AddRange(ClientEventKeys.Build(ClientEventType.Log, "info", null, application, "2026-12-16-12"));
        await context.SaveChangesAsync(Ct);

        await TestTasks.CreateCounterAggregator(_fixture.CreateContext()).ExecuteAsync(Ct);

        var keys = await _fixture.CreateContext().Set<Statistic>()
            .AsNoTracking()
            .Where(x => x.Key.StartsWith(ClientEventKeys.AppPrefix))
            .Select(x => x.Key)
            .ToListAsync(Ct);
        keys.ShouldHaveSingleItem().ShouldContain(":Shop-Web:");
    }

    [TimedFact]
    public async Task Flush_OtelOnly_WritesNoRow()
    {
        await using var host = Build(x => x.Sink = RecordingSink.Otel);
        host.Services.GetRequiredService<ClientIngestRejections>().Track(ClientIngestRejection.OriginNotAllowed, "https://other.test");

        await Flusher(host).FlushAsync(Ct);

        (await _fixture.CreateContext().Set<Counter>().AnyAsync(Ct)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetSetup_RefusedRequests_AddUpFoldedAndPendingOfTheLastDay()
    {
        await using var host = Build();
        var rejections = host.Services.GetRequiredService<ClientIngestRejections>();
        rejections.Track(ClientIngestRejection.OriginNotAllowed, "https://other.test");
        rejections.Track(ClientIngestRejection.OriginNotAllowed, "https://other.test");
        rejections.Track(ClientIngestRejection.InvalidName, "https://code.test");
        await Flusher(host).FlushAsync(Ct);
        await SeedStatisticAsync(Now.AddHours(-2), 5);
        await SeedStatisticAsync(Now.AddHours(-30), 100);

        var setup = await SetupAsync(host);

        setup.Rejections.Select(x => (x.Reason, x.Origin, x.Count, x.IsAllowedNow)).ShouldBe(
        [
            (ClientIngestRejection.OriginNotAllowed, "https://other.test", 7, false),
            (ClientIngestRejection.InvalidName, "https://code.test", 1, false),
        ]);
        setup.Rejections[0].LastHour.ShouldBe(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));
    }

    [TimedFact]
    public async Task GetSetup_HourThatBeganBeforeTheWindow_IsCounted()
    {
        // The window is 24 hours to the hour: the bucket of 12:00 yesterday holds refusals after 12:10 too.
        await SeedStatisticAsync(Now.AddHours(-24), 4);
        await using var host = Build();

        (await SetupAsync(host)).Rejections.ShouldHaveSingleItem().Count.ShouldBe(4);
    }

    [TimedFact]
    public async Task GetSetup_HoursRolledUpToADay_AreCounted()
    {
        // A host that keeps hourly statistics less than a day: StatisticRollup has moved the hours to a daily row.
        var hourly = ClientIngestRejectionKeys.Build(ClientIngestRejection.OriginNotAllowed, "https://other.test", Now);
        var context = _fixture.CreateContext();
        context.Set<Statistic>().Add(new Statistic
        {
            Key = hourly[..hourly.LastIndexOf($":{MetricTiers.HourlyMarker}:", StringComparison.Ordinal)] + MetricTiers.Suffix(MetricTier.Daily, Now, fineMinutes: 5),
            Value = 6,
        });
        await context.SaveChangesAsync(Ct);
        await using var host = Build();

        (await SetupAsync(host)).Rejections.ShouldHaveSingleItem().Count.ShouldBe(6);
    }

    [TimedFact]
    public async Task GetSetup_OriginAllowedAfterItWasRefused_SaysSo()
    {
        await SeedStatisticAsync(Now, 3);
        await using var host = Build(x => x.AllowOrigin("https://other.test"));
        host.Services.GetRequiredService<ClientFrontends>().MarkMapped("/warp/ingest");

        (await SetupAsync(host)).Rejections.ShouldHaveSingleItem().IsAllowedNow.ShouldBeTrue();
    }

    [TimedFact]
    public async Task GetSetup_OriginAllowedInAProcessThatDoesNotMapTheEndpoint_ClaimsNothing()
    {
        // Its allowed origins need not be the endpoint's: the dashboard may run in another process.
        await SeedStatisticAsync(Now, 3);
        await using var host = Build(x => x.AllowOrigin("https://other.test"));

        (await SetupAsync(host)).Rejections.ShouldHaveSingleItem().IsAllowedNow.ShouldBeFalse();
    }

    [TimedFact]
    public async Task SetupRoute_EndpointMappedHere_GivesThePathForTheScriptTag()
    {
        await using var host = Build();
        await using var dashboard = await StartDashboardAsync(host);
        using var client = dashboard.GetDashboardTestClient();
        (await client.GetFromJsonAsync<ClientFrontendSetupModel>("/warp/api/client/setup", Ct))!.IngestPath.ShouldBeNull();

        host.Services.GetRequiredService<ClientFrontends>().MarkMapped("/warp/ingest");

        (await client.GetFromJsonAsync<ClientFrontendSetupModel>("/warp/api/client/setup", Ct))!.IngestPath.ShouldBe("/warp/ingest");
    }

    private static ClientIngestRejectionFlusher<TestContext> Flusher(AddWarpOnlyTestHost host)
        => host.Services.GetServices<IHostedService>()
            .OfType<ClientIngestRejectionFlusher<TestContext>>()
            .Single();

    private static async Task<ClientFrontendSetupModel> SetupAsync(AddWarpOnlyTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IClientFrontendQueryService>().GetSetup(Ct);
    }

    private static async Task<WebApplication> StartDashboardAsync(AddWarpOnlyTestHost host)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => host.Services.CreateScope());
        builder.Services.AddScoped(x => x.GetRequiredService<IServiceScope>().ServiceProvider.GetRequiredService<IClientFrontendQueryService>());
        builder.Services.AddScoped(x => x.GetRequiredService<IServiceScope>().ServiceProvider.GetRequiredService<IClientEventQueryService>());
        var app = builder.Build();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(CancellationToken.None);

        return app;
    }

    private AddWarpOnlyTestHost Build(Action<WarpClientObservabilityOptions>? configure = null)
        => AddWarpOnlyTestHost.Build(
            _fixture,
            x => x.AddClientObservability(o =>
            {
                o.AllowOrigin("https://code.test");
                configure?.Invoke(o);
            }),
            x =>
            {
                x.AddSingleton<TimeProvider>(_time);
                x.AddLogging();
            });

    private async Task SeedEventsAsync(params string[] applications)
    {
        var context = _fixture.CreateContext();
        context.Set<ClientEventLog>().AddRange(applications.Select(x =>
            new ClientEventLog
            {
                Application = x,
                Type = ClientEventType.Log,
                Timestamp = Now,
                ReceivedAt = Now,
            }));
        await context.SaveChangesAsync(Ct);
    }

    private async Task SeedStatisticAsync(DateTime hour, int value)
    {
        var context = _fixture.CreateContext();
        context.Set<Statistic>().Add(new Statistic
        {
            Key = ClientIngestRejectionKeys.Build(ClientIngestRejection.OriginNotAllowed, "https://other.test", hour),
            Value = value,
        });
        await context.SaveChangesAsync(Ct);
    }

    private sealed class BrokenScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("The database is away.");
    }
}
