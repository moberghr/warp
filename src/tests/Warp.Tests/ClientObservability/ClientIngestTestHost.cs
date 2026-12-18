using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Http.ClientObservability;

namespace Warp.Tests.ClientObservability;

/// <summary>The ingest endpoint on a TestServer with a recorder that keeps what it is given.</summary>
internal sealed class ClientIngestTestHost : IClientEventRecorder, IAsyncDisposable
{
    public const string IngestPath = "/warp/ingest";

    private readonly WebApplication _app;

    private ClientIngestTestHost(string application, Action<WarpClientObservabilityOptions>? configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.Configure<WarpClientObservabilityOptions>(x =>
        {
#pragma warning disable CS0618 // A key gives these tests any application name they ask for.
            x.AddIngestKey(application, "pk_test");
#pragma warning restore CS0618
            configure?.Invoke(x);
        });
        builder.Services.AddSingleton(x => new ClientIngestRateLimiter(
            x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value.RateLimitPerMinute,
            x.GetRequiredService<TimeProvider>()));
        builder.Services.AddKeyedSingleton(ClientIngestRateLimiter.ApplicationBudgetKey, (x, _) => new ClientIngestRateLimiter(
            x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value.MaxEventsPerApplicationPerMinute,
            x.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ClientFrontends>();
        builder.Services.AddSingleton<ClientIngestRejections>();
        builder.Services.AddSingleton<IClientEventRecorder>(this);

        _app = builder.Build();
        _app.MapWarpClientObservability();
    }

    public List<ClientEventRecord> Records { get; } = [];

    public HttpClient Client { get; private set; } = null!;

    public static async Task<ClientIngestTestHost> StartAsync(Action<WarpClientObservabilityOptions>? configure = null, string application = "shop")
    {
        var host = new ClientIngestTestHost(application, configure);
        await host._app.StartAsync(Xunit.TestContext.Current.CancellationToken);
        host.Client = host._app.GetTestClient();

        return host;
    }

    public bool Record(ClientEventRecord record)
    {
        Records.Add(record);

        return true;
    }

    // Raw JSON, not a serialized object: what a hand-made post can carry (escapes, odd shapes) is the point.
    public async Task PostAsync(string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, IngestPath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-warp-key", "pk_test");

        using var response = await Client.SendAsync(request, Xunit.TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
