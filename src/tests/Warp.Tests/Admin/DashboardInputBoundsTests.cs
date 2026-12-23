using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Concurrency;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;
using Warp.Dashboard.Extensions;
using Warp.Tests.Helpers;

namespace Warp.Tests.Admin;

/// <summary>Dashboard routes answer 400 with a message for a request past their bounds, before any service runs.</summary>
[Trait("Category", "NoDb")]
public class DashboardInputBoundsTests
{
    private readonly Mock<IJobCommandService> _commands = new(MockBehavior.Strict);
    private readonly Mock<IJobGroupQueryService> _groups = new(MockBehavior.Strict);
    private readonly Mock<IConcurrencyLimitManager> _concurrency = new(MockBehavior.Strict);

    [TimedTheory]
    [InlineData("delete")]
    [InlineData("requeue")]
    public async Task BulkJobs_MoreThanTheCap_Returns400WithAMessage(string action)
    {
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();
        var body = new BulkJobRequest { JobIds = [.. Enumerable.Range(0, WarpEndpoints.MaxBulkJobIds + 1).Select(_ => Guid.NewGuid())] };

        var response = await client.PostAsJsonAsync($"/warp/api/jobs/bulk/{action}", body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("at most 10000 job ids");
    }

    [TimedFact]
    public async Task BulkDelete_AtTheCap_CallsTheService()
    {
        _commands.Setup(x => x.BulkDeleteJobs(It.IsAny<Guid[]>())).ReturnsAsync(new BulkResultModel());
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();
        var body = new BulkJobRequest { JobIds = [.. Enumerable.Range(0, WarpEndpoints.MaxBulkJobIds).Select(_ => Guid.NewGuid())] };

        var response = await client.PostAsJsonAsync("/warp/api/jobs/bulk/delete", body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _commands.Verify(x => x.BulkDeleteJobs(It.Is<Guid[]>(y => y.Length == WarpEndpoints.MaxBulkJobIds)), Times.Once);
    }

    [TimedFact]
    public async Task BulkRequeue_AtTheCap_CallsTheService()
    {
        _commands.Setup(x => x.BulkRequeueJobs(It.IsAny<Guid[]>())).ReturnsAsync(new BulkResultModel());
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();
        var body = new BulkJobRequest { JobIds = [.. Enumerable.Range(0, WarpEndpoints.MaxBulkJobIds).Select(_ => Guid.NewGuid())] };

        var response = await client.PostAsJsonAsync("/warp/api/jobs/bulk/requeue", body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _commands.Verify(x => x.BulkRequeueJobs(It.Is<Guid[]>(y => y.Length == WarpEndpoints.MaxBulkJobIds)), Times.Once);
    }

    [TimedTheory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task ConcurrencyRoutes_NameExactlyAsLongAsTheColumn_ReachTheManager(string method)
    {
        var name = new string('n', WarpEndpoints.MaxConcurrencyNameLength);
        var info = new ConcurrencyLimitInfo(name, 5, DateTime.UtcNow);
        _concurrency.Setup(x => x.AddOrUpdateLimit(name, 5, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _concurrency.Setup(x => x.GetLimit(name, It.IsAny<CancellationToken>())).ReturnsAsync(info);
        _concurrency.Setup(x => x.RemoveLimit(name, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();

        var response = method switch
        {
            "POST" => await client.PostAsJsonAsync("/warp/api/concurrency", new UpsertConcurrencyLimitRequest(name, 5), Ct),
            "PUT" => await client.PutAsJsonAsync($"/warp/api/concurrency/{name}", new UpdateConcurrencyLimitRequest(5), Ct),
            "GET" => await client.GetAsync($"/warp/api/concurrency/{name}", Ct),
            _ => await client.DeleteAsync($"/warp/api/concurrency/{name}", Ct),
        };

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        if (string.Equals(method, "DELETE", StringComparison.Ordinal))
        {
            _concurrency.Verify(x => x.RemoveLimit(name, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            _concurrency.Verify(x => x.GetLimit(name, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [TimedFact]
    public async Task ConcurrencyPost_NameLongerThanTheColumn_Returns400WithAMessage()
    {
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();
        var body = new UpsertConcurrencyLimitRequest(new string('n', WarpEndpoints.MaxConcurrencyNameLength + 1), 5);

        var response = await client.PostAsJsonAsync("/warp/api/concurrency", body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("at most 200 characters");
    }

    [TimedFact]
    public async Task ConcurrencyPut_NameLongerThanTheColumn_Returns400WithAMessage()
    {
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();

        var response = await client.PutAsJsonAsync($"/warp/api/concurrency/{new string('n', WarpEndpoints.MaxConcurrencyNameLength + 1)}", new UpdateConcurrencyLimitRequest(5), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("at most 200 characters");
    }

    [TimedFact]
    public async Task ConcurrencyGet_NameLongerThanTheColumn_Returns400WithAMessage()
    {
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();

        var response = await client.GetAsync($"/warp/api/concurrency/{new string('n', WarpEndpoints.MaxConcurrencyNameLength + 1)}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("at most 200 characters");
    }

    [TimedFact]
    public async Task ConcurrencyDelete_NameLongerThanTheColumn_Returns400WithAMessage()
    {
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();

        var response = await client.DeleteAsync($"/warp/api/concurrency/{new string('n', WarpEndpoints.MaxConcurrencyNameLength + 1)}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("at most 200 characters");
    }

    [TimedTheory]
    [InlineData("messages", "gone")]
    [InlineData("batches", "gone")]
    [InlineData("messages", "3")]
    [InlineData("batches", "Enqueued,Awaiting")]
    public async Task GroupJobs_NotOneDeclaredStateName_Returns400WithAMessage(string kind, string state)
    {
        _groups.Setup(x => x.GetJobGroupJobs(It.IsAny<Guid>(), It.IsAny<BaseListRequest>(), state))
            .ThrowsAsync(UnknownState(state));
        await using var app = await StartAsync();
        using var client = app.GetDashboardTestClient();

        var response = await client.GetAsync($"/warp/api/{kind}/{Guid.NewGuid()}/jobs?page=0&pageSize=20&state={Uri.EscapeDataString(state)}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("Unknown job state");
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static ArgumentException UnknownState(string state) => new($"Unknown job state '{state}'.", nameof(state));

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_commands.Object);
        builder.Services.AddSingleton(_groups.Object);
        builder.Services.AddSingleton(_concurrency.Object);

        var app = builder.Build();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(Ct);

        return app;
    }
}
