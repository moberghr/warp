using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Core.Services;
using Warp.Dashboard;
using Warp.Dashboard.Endpoints;

namespace Warp.Tests.Admin;

/// <summary>
/// Cancel and Delete are two routes onto two service methods (#477): the dashboard's Cancel button used
/// to post to the delete route, so a cancelled job ended Deleted.
/// </summary>
[Trait("Category", "NoDb")]
public class DashboardJobCancelEndpointTests
{
    private static readonly Guid JobId = Guid.Parse("4f0b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d");

    [TimedFact]
    public async Task PostCancel_CallsCancelJobAndNotDeleteJob()
    {
        var commands = new Mock<IJobCommandService>();

        var status = await PostAsync($"/warp/api/jobs/{JobId}/cancel", commands);

        status.ShouldBe(HttpStatusCode.OK);
        commands.Verify(x => x.CancelJob(JobId), Times.Once);
        commands.Verify(x => x.DeleteJob(It.IsAny<Guid>()), Times.Never);
    }

    [TimedFact]
    public async Task PostDelete_CallsDeleteJobAndNotCancelJob()
    {
        var commands = new Mock<IJobCommandService>();

        var status = await PostAsync($"/warp/api/jobs/{JobId}/delete", commands);

        status.ShouldBe(HttpStatusCode.OK);
        commands.Verify(x => x.DeleteJob(JobId), Times.Once);
        commands.Verify(x => x.CancelJob(It.IsAny<Guid>()), Times.Never);
    }

    private static async Task<HttpStatusCode> PostAsync(string path, Mock<IJobCommandService> commands)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped(_ => commands.Object);

        await using var app = builder.Build();
        app.MapWarpApiEndpoints(new WarpDashboardOptions(), []);
        await app.StartAsync(CancellationToken.None);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-Warp-Request", "1");

        using var response = await client.SendAsync(request, CancellationToken.None);

        return response.StatusCode;
    }
}
