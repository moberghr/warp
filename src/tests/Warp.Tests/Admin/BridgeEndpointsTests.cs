using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core.Bridging;
using Warp.Core.Models;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;

namespace Warp.Tests.Admin;

// The Bridges page's four routes against a stubbed IBridgeQueueQueryService: the 404s that hide the page, and the
// query-string parameters (window, cursor, page size) passed through with their defaults.
[Trait("Category", "NoDb")]
public sealed class BridgeEndpointsTests : IAsyncDisposable
{
    private const string Id = "0123456789abcdef";

    private readonly Mock<IBridgeQueueQueryService> _bridges = new();
    private WebApplication? _app;

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    [TimedTheory]
    [InlineData("/warp/api/bridges/queues")]
    [InlineData("/warp/api/bridges/queues/" + Id)]
    [InlineData("/warp/api/bridges/queues/" + Id + "/messages")]
    [InlineData("/warp/api/bridges/queues/" + Id + "/sent")]
    public async Task Get_NoBridgeRegistered_IsNotFound(string path)
    {
        using var client = await ClientAsync(registerBridges: false);

        (await client.GetAsync(path, CT)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [TimedTheory]
    [InlineData("/warp/api/bridges/queues")]
    [InlineData("/warp/api/bridges/queues/" + Id + "/messages")]
    [InlineData("/warp/api/bridges/queues/" + Id + "/sent")]
    public async Task Get_NoQueueKnownYet_IsNotFound(string path)
    {
        _bridges.Setup(x => x.HasQueuesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var client = await ClientAsync();

        (await client.GetAsync(path, CT)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [TimedTheory]
    [InlineData("", 24)]
    [InlineData("?hours=168", 168)]
    public async Task GetQueues_PassesTheWindowWithItsDefault(string query, int hours)
    {
        _bridges.Setup(x => x.HasQueuesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _bridges.Setup(x => x.ListAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var client = await ClientAsync();

        (await client.GetAsync("/warp/api/bridges/queues" + query, CT)).StatusCode.ShouldBe(HttpStatusCode.OK);

        _bridges.Verify(x => x.ListAsync(hours, It.IsAny<CancellationToken>()));
    }

    [TimedFact]
    public async Task GetQueue_UnknownId_IsNotFound()
    {
        _bridges.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync((BridgeQueueDetailModel?)null);
        using var client = await ClientAsync();

        (await client.GetAsync("/warp/api/bridges/queues/unknown", CT)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [TimedTheory]
    [InlineData("", 24)]
    [InlineData("?hours=6", 6)]
    public async Task GetQueue_KnownId_ReturnsItForTheWindow(string query, int hours)
    {
        _bridges.Setup(x => x.GetAsync(Id, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BridgeQueueDetailModel());
        using var client = await ClientAsync();

        (await client.GetAsync($"/warp/api/bridges/queues/{Id}{query}", CT)).StatusCode.ShouldBe(HttpStatusCode.OK);

        _bridges.Verify(x => x.GetAsync(Id, hours, It.IsAny<CancellationToken>()));
    }

    [TimedTheory]
    [InlineData("", null, 25)]
    [InlineData("?before=cursor-1&limit=50", "cursor-1", 50)]
    public async Task GetMessages_PassesTheCursorAndPageSizeWithTheirDefaults(string query, string? before, int limit)
    {
        _bridges.Setup(x => x.HasQueuesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _bridges.Setup(x => x.RecentMessagesAsync(Id, It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BridgeReceivedPageModel());
        using var client = await ClientAsync();

        (await client.GetAsync($"/warp/api/bridges/queues/{Id}/messages{query}", CT)).StatusCode.ShouldBe(HttpStatusCode.OK);

        _bridges.Verify(x => x.RecentMessagesAsync(Id, before, limit, It.IsAny<CancellationToken>()));
    }

    [TimedTheory]
    [InlineData("", null, 25)]
    [InlineData("?before=cursor-2&limit=10", "cursor-2", 10)]
    public async Task GetSent_PassesTheCursorAndPageSizeWithTheirDefaults(string query, string? before, int limit)
    {
        _bridges.Setup(x => x.HasQueuesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _bridges.Setup(x => x.SentMessagesAsync(Id, It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BridgeSentPageModel());
        using var client = await ClientAsync();

        (await client.GetAsync($"/warp/api/bridges/queues/{Id}/sent{query}", CT)).StatusCode.ShouldBe(HttpStatusCode.OK);

        _bridges.Verify(x => x.SentMessagesAsync(Id, before, limit, It.IsAny<CancellationToken>()));
    }

    private async Task<HttpClient> ClientAsync(bool registerBridges = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.WebHost.UseDefaultServiceProvider(x => x.ValidateScopes = true);
        if (registerBridges)
        {
            builder.Services.AddScoped(_ => _bridges.Object);
        }

        _app = builder.Build();
        _app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await _app.StartAsync(CT);

        return _app.GetTestClient();
    }
}
