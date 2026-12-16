using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.Observability;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// Frontend applications managed in the dashboard (§8.27) on the real database: the writes and their audit lines, the
/// read, the routes, and how a change reaches the ingest endpoint's in-memory key table.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientAppTestsBase : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private readonly IDatabaseFixture _fixture;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    protected ClientAppTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task Create_NewName_StoresTheApplicationWithOneEnabledKey()
    {
        await using var host = Build();

        var result = await CommandAsync(host, x => x.Create(" shop-web ", ["https://Shop.test/"], "https://api.test/warp/ingest/client.js", "alice", Ct));

        result.Status.ShouldBe(ClientAppWriteStatus.Done);
        var app = await _fixture.CreateContext().Set<ClientApp>().SingleAsync(Ct);
        app.Id.ShouldBe(result.Id);
        app.Name.ShouldBe("shop-web");
        app.AllowedOrigins.ShouldBe("https://shop.test");
        app.IngestUrl.ShouldBe("https://api.test/warp/ingest");
        app.CreatedBy.ShouldBe("alice");
        app.CreatedAt.ShouldBe(Now);
        var key = await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(Ct);
        key.ClientAppId.ShouldBe(app.Id);
        key.Key.ShouldStartWith(ClientAppValidation.KeyPrefix);
        key.DisabledAt.ShouldBeNull();
        host.ApplicationCommands.Count.ShouldBe(0);
    }

    [TimedTheory]
    [InlineData("shop-web")]
    [InlineData("SHOP-WEB")]
    public async Task Create_NameInUse_IsRefusedIgnoringCase(string name)
    {
        await using var host = Build();
        await SeedAsync("shop-web");

        (await CommandAsync(host, x => x.Create(name, null, null, "alice", Ct))).Status.ShouldBe(ClientAppWriteStatus.NameTaken);

        (await _fixture.CreateContext().Set<ClientApp>().CountAsync(Ct)).ShouldBe(1);
    }

    [TimedTheory]
    [InlineData("", null, null)]
    [InlineData("shop", "https://*.test", null)]
    [InlineData("shop", null, "/warp/ingest")]
    public async Task Create_RefusedValue_SaysWhyAndStoresNothing(string name, string? origin, string? url)
    {
        await using var host = Build();

        var result = await CommandAsync(host, x => x.Create(name, origin is null ? null : [origin], url, "alice", Ct));

        result.Status.ShouldBe(ClientAppWriteStatus.Invalid);
        result.Error.ShouldNotBeNullOrEmpty();
        (await _fixture.CreateContext().Set<ClientApp>().AnyAsync(Ct)).ShouldBeFalse();
    }

    [TimedFact]
    public async Task ApplicationWrites_AuditTheUserAndTheApplication_NeverAWholeKey()
    {
        await using var host = Build();
        var app = await CommandAsync(host, x => x.Create("shop", null, null, "alice", Ct));
        var key = await _fixture.CreateContext().Set<ClientAppKey>().Select(x => x.Key).SingleAsync(Ct);

        await CommandAsync(host, x => x.UpdateSettings(app.Id, ["https://shop.test"], null, "alice", Ct));
        await CommandAsync(host, x => x.Delete(app.Id, "alice", Ct));

        AssertAudit(expected: 3, key);
    }

    [TimedFact]
    public async Task KeyWrites_AuditTheUserAndTheApplication_NeverAWholeKey()
    {
        await using var host = Build();
        var (appId, _) = await SeedAsync("shop");
        var added = await CommandAsync(host, x => x.CreateKey(appId, "second", "alice", Ct));
        var key = await _fixture.CreateContext().Set<ClientAppKey>().Where(x => x.Id == added.Id).Select(x => x.Key).SingleAsync(Ct);

        await CommandAsync(host, x => x.SetKeyEnabled(added.Id, isEnabled: false, "alice", Ct));
        await CommandAsync(host, x => x.SetKeyEnabled(added.Id, isEnabled: true, "alice", Ct));
        await CommandAsync(host, x => x.DeleteKey(added.Id, "alice", Ct));

        AssertAudit(expected: 4, key);
    }

    [TimedFact]
    public async Task SetKeyEnabled_Disable_StampsWhoAndWhen_EnableClearsIt()
    {
        await using var host = Build();
        var (_, keyId) = await SeedAsync("shop");

        await CommandAsync(host, x => x.SetKeyEnabled(keyId, isEnabled: false, "bob", Ct));
        var disabled = await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(Ct);
        await CommandAsync(host, x => x.SetKeyEnabled(keyId, isEnabled: true, "bob", Ct));
        var enabled = await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(Ct);

        disabled.DisabledAt.ShouldBe(Now);
        disabled.DisabledBy.ShouldBe("bob");
        enabled.DisabledAt.ShouldBeNull();
        enabled.DisabledBy.ShouldBeNull();
    }

    [TimedFact]
    public async Task CreateKey_AtTheLimit_IsRefused()
    {
        await using var host = Build();
        var (appId, _) = await SeedAsync("shop", keys: ClientAppValidation.MaxKeysPerApp);

        (await CommandAsync(host, x => x.CreateKey(appId, null, "alice", Ct))).Status.ShouldBe(ClientAppWriteStatus.Invalid);
    }

    [TimedFact]
    public async Task Delete_RemovesItsKeysOnly()
    {
        await using var host = Build();
        var (appId, _) = await SeedAsync("shop", keys: 2);
        await SeedAsync("blog");

        (await CommandAsync(host, x => x.Delete(appId, "alice", Ct))).Status.ShouldBe(ClientAppWriteStatus.Done);

        (await _fixture.CreateContext().Set<ClientApp>().SingleAsync(Ct)).Name.ShouldBe("blog");
        (await _fixture.CreateContext().Set<ClientAppKey>().CountAsync(Ct)).ShouldBe(1);
    }

    [TimedFact]
    public async Task Writes_UnknownId_AreNotFound()
    {
        await using var host = Build();

        ClientAppWriteResult[] results =
        [
            await CommandAsync(host, x => x.UpdateSettings(404, null, null, "alice", Ct)),
            await CommandAsync(host, x => x.Delete(404, "alice", Ct)),
            await CommandAsync(host, x => x.CreateKey(404, null, "alice", Ct)),
            await CommandAsync(host, x => x.SetKeyEnabled(404, isEnabled: false, "alice", Ct)),
            await CommandAsync(host, x => x.DeleteKey(404, "alice", Ct)),
        ];

        results.ShouldAllBe(x => x.Status == ClientAppWriteStatus.NotFound);
    }

    [TimedFact]
    public async Task GetApps_ReturnsStoredAppsByNameAndTheCodeKeysOfThisProcess()
    {
        await using var host = Build(x => x.PublicIngestUrl = "https://api.test/warp/ingest/");
        await SeedAsync("shop", keys: 2);
        await SeedAsync("blog");
        await using var scope = host.Services.CreateAsyncScope();

        var all = await scope.ServiceProvider.GetRequiredService<IClientAppQueryService>().GetApps(ct: Ct);

        all.Apps.Select(x => x.Name).ShouldBe(["blog", "shop"]);
        all.Apps[1].Keys.Count.ShouldBe(2);
        all.CodeKeys.ShouldHaveSingleItem().Application.ShouldBe("code-app");
        all.PublicIngestUrl.ShouldBe("https://api.test/warp/ingest");
        all.SuggestedIngestPath.ShouldBe("/warp/ingest");
    }

    [TimedFact]
    public async Task GetApps_ByName_LeavesOutTheOthers()
    {
        await using var host = Build();
        await SeedAsync("shop");
        await SeedAsync("blog");
        await using var scope = host.Services.CreateAsyncScope();

        var one = await scope.ServiceProvider.GetRequiredService<IClientAppQueryService>().GetApps("shop", Ct);

        one.Apps.ShouldHaveSingleItem().Name.ShouldBe("shop");
        one.CodeKeys.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Start_EnabledKeysOnly_AreAcceptedBeforeTheHostServesRequests()
    {
        var (_, enabled) = await SeedAsync("shop", origins: "https://shop.test");
        await SeedAsync("blog", isDisabled: true);
        await using var host = Build();
        var refresher = Refresher(host);

        await refresher.StartAsync(Ct);

        try
        {
            var table = host.Services.GetRequiredService<ClientIngestKeyTable>();
            table.TryResolve("shop-1", out var key).ShouldBeTrue();
            key!.Application.ShouldBe("shop");
            key.StoredKeyId.ShouldBe(enabled);
            table.IsOriginAllowed(key, "https://shop.test").ShouldBeTrue();
            table.TryResolve("blog-1", out _).ShouldBeFalse();
        }
        finally
        {
            await refresher.StopAsync(Ct);
        }
    }

    [TimedFact]
    public async Task Change_InTheSameProcess_AppliesWithoutWaitingForTheInterval()
    {
        // An hour: only the signal the write raises can bring the change in.
        await using var host = Build(x => x.KeyRefreshInterval = TimeSpan.FromHours(1));
        var (_, keyId) = await SeedAsync("shop");
        var refresher = Refresher(host);
        var table = host.Services.GetRequiredService<ClientIngestKeyTable>();
        await refresher.StartAsync(Ct);

        try
        {
            table.TryResolve("shop-1", out _).ShouldBeTrue();
            await CommandAsync(host, x => x.SetKeyEnabled(keyId, isEnabled: false, "alice", Ct));
            await WarpTestServer.WaitUntil(() => Task.FromResult(!table.TryResolve("shop-1", out _)), TimeSpan.FromSeconds(5));

            await CommandAsync(host, x => x.SetKeyEnabled(keyId, isEnabled: true, "alice", Ct));
            await WarpTestServer.WaitUntil(() => Task.FromResult(table.TryResolve("shop-1", out _)), TimeSpan.FromSeconds(5));
        }
        finally
        {
            await refresher.StopAsync(Ct);
        }
    }

    [TimedFact]
    public async Task Refresh_DatabaseRefuses_KeepsTheLastTableAndWarnsOnce()
    {
        await using var host = Build();
        await SeedAsync("shop");
        var refresher = Refresher(host);
        var table = host.Services.GetRequiredService<ClientIngestKeyTable>();
        await refresher.RefreshAsync(Ct);
        var failing = ActivatorUtilities.CreateInstance<ClientIngestKeyRefresher<TestContext>>(host.Services, table, new BrokenScopeFactory());

        await failing.RefreshAsync(Ct);
        await failing.RefreshAsync(Ct);

        table.TryResolve("shop-1", out _).ShouldBeTrue();
        table.TryResolve("pk_code", out _).ShouldBeTrue();
        _logs.Logs.Count(x => x.Level == LogLevel.Warning && x.Category.Contains("ClientIngestKeyRefresher", StringComparison.Ordinal)).ShouldBe(1);
    }

    [TimedFact]
    public async Task WriteLastUsed_WritesTheFirstUseAtOnce_ThenOncePerMinute_AndNeverMovesBack()
    {
        await using var host = Build();
        await SeedAsync("shop");
        var refresher = Refresher(host);
        var table = host.Services.GetRequiredService<ClientIngestKeyTable>();
        await refresher.RefreshAsync(Ct);
        table.TryResolve("shop-1", out var key).ShouldBeTrue();

        table.MarkUsed(key!, Now.AddSeconds(1));
        await refresher.WriteLastUsedAsync(Ct);
        (await LastUsedAsync()).ShouldBe(Now.AddSeconds(1));

        table.MarkUsed(key!, Now.AddSeconds(20));
        await refresher.WriteLastUsedAsync(Ct);
        (await LastUsedAsync()).ShouldBe(Now.AddSeconds(1));

        _time.Advance(TimeSpan.FromMinutes(1));
        await refresher.WriteLastUsedAsync(Ct);
        (await LastUsedAsync()).ShouldBe(Now.AddSeconds(20));

        _time.Advance(TimeSpan.FromMinutes(1));
        table.MarkUsed(key!, Now);
        await refresher.WriteLastUsedAsync(Ct);
        (await LastUsedAsync()).ShouldBe(Now.AddSeconds(20));
    }

    [TimedFact]
    public async Task ApplicationRoutes_AuthorIsTheSignedInUser_AndRefusalsMapToTheirStatus()
    {
        await using var host = Build();
        await using var dashboard = await StartDashboardAsync(host, "alice");
        using var client = dashboard.GetDashboardTestClient();

        (await client.PostAsJsonAsync("/warp/api/client/apps", new { name = "shop", createdBy = "mallory" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/warp/api/client/apps", new { name = "Shop" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync("/warp/api/client/apps", new { name = string.Empty }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var created = (await client.GetFromJsonAsync<ClientAppsModel>("/warp/api/client/apps?name=shop", Ct))!.Apps.ShouldHaveSingleItem();
        (await client.PutAsJsonAsync($"/warp/api/client/apps/{created.Id}", new { allowedOrigins = new[] { "https://shop.test" } }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var updated = (await client.GetFromJsonAsync<ClientAppsModel>("/warp/api/client/apps", Ct))!.Apps.ShouldHaveSingleItem();
        (await client.DeleteAsync($"/warp/api/client/apps/{created.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.DeleteAsync($"/warp/api/client/apps/{created.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        created.CreatedBy.ShouldBe("alice");
        updated.AllowedOrigins.ShouldBe(["https://shop.test"]);
    }

    [TimedFact]
    public async Task KeyRoutes_CreateDisableEnableDelete_ReachTheKey()
    {
        var (appId, keyId) = await SeedAsync("shop");
        await using var host = Build();
        await using var dashboard = await StartDashboardAsync(host, "alice");
        using var client = dashboard.GetDashboardTestClient();

        (await client.PostAsJsonAsync($"/warp/api/client/apps/{appId}/keys", new { label = "next" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync($"/warp/api/client/keys/{keyId}/disable", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var disabled = await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(x => x.Id == keyId, Ct);
        (await client.PostAsync($"/warp/api/client/keys/{keyId}/enable", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var enabled = await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(x => x.Id == keyId, Ct);
        (await client.DeleteAsync($"/warp/api/client/keys/{keyId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.DeleteAsync($"/warp/api/client/keys/{keyId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        disabled.DisabledBy.ShouldBe("alice");
        enabled.DisabledAt.ShouldBeNull();
        (await _fixture.CreateContext().Set<ClientAppKey>().SingleAsync(Ct)).Label.ShouldBe("next");
    }

    private static ClientIngestKeyRefresher<TestContext> Refresher(AddWarpOnlyTestHost host)
        => host.Services.GetServices<IHostedService>()
            .OfType<ClientIngestKeyRefresher<TestContext>>()
            .Single();

    // One scope per call, as one request has.
    private static async Task<ClientAppWriteResult> CommandAsync(AddWarpOnlyTestHost host, Func<IClientAppCommandService, Task<ClientAppWriteResult>> act)
    {
        await using var scope = host.Services.CreateAsyncScope();

        return await act(scope.ServiceProvider.GetRequiredService<IClientAppCommandService>());
    }

    private static async Task<WebApplication> StartDashboardAsync(AddWarpOnlyTestHost host, string user)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => host.Services.CreateScope());
        builder.Services.AddScoped(x => x.GetRequiredService<IServiceScope>().ServiceProvider.GetRequiredService<IClientAppQueryService>());
        builder.Services.AddScoped(x => x.GetRequiredService<IServiceScope>().ServiceProvider.GetRequiredService<IClientAppCommandService>());
        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "test"));

            return next(context);
        });
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(CancellationToken.None);

        return app;
    }

    private AddWarpOnlyTestHost Build(Action<WarpClientObservabilityOptions>? configure = null)
        => AddWarpOnlyTestHost.Build(
            _fixture,
            x => x.AddClientObservability(o =>
            {
                o.AddIngestKey("code-app", "pk_code");
                configure?.Invoke(o);
            }),
            x =>
            {
                x.AddSingleton<TimeProvider>(_time);
                x.AddLogging(y => y.AddProvider(_logs).AddFilter("Warp", LogLevel.Information));
            });

    private void AssertAudit(int expected, string key)
    {
        var audit = _logs.Logs
            .Where(x => x.Category.Contains("ClientAppCommandService", StringComparison.Ordinal))
            .ToList();
        audit.Count.ShouldBe(expected);
        audit.ShouldAllBe(x => x.Level == LogLevel.Information);
        audit.ShouldAllBe(x => x.Message.Contains("alice") && x.Message.Contains("'shop'"));
        audit.ShouldAllBe(x => !x.Message.Contains(key));
    }

    private async Task<(int AppId, int KeyId)> SeedAsync(string name, int keys = 1, string? origins = null, bool isDisabled = false)
    {
        var context = _fixture.CreateContext();
        var app = new ClientApp
        {
            Name = name,
            AllowedOrigins = origins,
            CreatedAt = Now,
            CreatedBy = "seed",
            UpdatedAt = Now,
        };
        context.Set<ClientApp>().Add(app);
        await context.SaveChangesAsync(Ct);
        var rows = Enumerable.Range(1, keys)
            .Select(x =>
                new ClientAppKey
                {
                    ClientAppId = app.Id,
                    Key = $"{name}-{x}",
                    CreatedAt = Now,
                    CreatedBy = "seed",
                    DisabledAt = isDisabled ? Now : null,
                })
            .ToList();
        context.Set<ClientAppKey>().AddRange(rows);
        await context.SaveChangesAsync(Ct);

        return (app.Id, rows[0].Id);
    }

    private Task<DateTime?> LastUsedAsync()
        => _fixture.CreateContext().Set<ClientAppKey>()
            .Select(x => x.LastUsedAt)
            .SingleAsync(Ct);

    private sealed class BrokenScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("The database is away.");
    }
}
