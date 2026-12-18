using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Http.ClientObservability;

namespace Warp.Tests.ClientObservability;

/// <summary>The ingest endpoint without an ingest key (§8.27): which name an event gets, what is refused and how it is counted.</summary>
[Trait("Category", "NoDb")]
public sealed class ClientKeylessIngestTests
{
    private const string Path = "/warp/ingest";
    private const string Origin = "https://shop.test";
    private const string OwnOrigin = "http://localhost";

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task Post_BareScriptTag_IsStoredUnderItsHostMarkedAsUnnamed()
    {
        await using var host = await Host.StartAsync(x => x.AllowOrigin("https://shop.test:8443"));

        (await host.PostAsync("https://shop.test:8443")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["~shop.test~8443"]);
        host.Rejected.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Post_PageNamesItself_IsStoredUnderThatName()
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(Origin, app: " shop-web ")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["shop-web"]);
    }

    [TimedTheory]
    [InlineData("page-name", null, "page-name")]
    [InlineData("page-name", "pk_test", "key-name")]
    [InlineData(null, "pk_test", "key-name")]
    public async Task Post_KeyAndPageName_TheKeyWins(string? app, string? key, string expected)
    {
        await using var host = await Host.StartAsync(AddKey);

        (await host.PostAsync(Origin, app, key)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe([expected]);
    }

    [TimedFact]
    public async Task Post_UnknownKey_IsRefusedEvenWhenThePageNamesItself()
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(Origin, "shop-web", "pk_typo")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        host.Applications.ShouldBeEmpty();
        host.Rejected[(ClientIngestRejection.UnknownKey, Origin)].ShouldBe(1);
    }

    [TimedFact]
    public async Task Post_OwnOrigin_NeedsNoEntry()
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(OwnOrigin)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["~localhost"]);
    }

    [TimedTheory]
    [InlineData("https://localhost", null)]
    [InlineData("https://shop.public.test", "same-origin")]
    public async Task Post_OwnOriginBehindAProxy_NeedsNoEntry(string origin, string? fetchSite)
    {
        // TLS ended at the proxy; in the second case it also sends its own Host. The app sees http://localhost in both.
        await using var host = await Host.StartAsync();

        (await host.PostAsync(origin, "shop-web", fetchSite: fetchSite)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["shop-web"]);
    }

    [TimedFact]
    public async Task Post_OwnPageThatHidesItsOrigin_IsShownByTheRequestsHost()
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync("null", fetchSite: "same-origin")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["~localhost"]);
    }

    [TimedTheory]
    [InlineData("http://localhost:5173", "same-site")]
    [InlineData("https://localhost.other.test", "cross-site")]

    // The same host, but the browser says otherwise: http and https on one host, or a proxy in between.
    [InlineData("http://localhost", "cross-site")]
    [InlineData("http://localhost", "same-site")]
    public async Task Post_AnotherPortOrHost_IsNotTheOwnOrigin(string origin, string fetchSite)
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(origin, fetchSite: fetchSite)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        host.Rejected[(ClientIngestRejection.OriginNotAllowed, origin)].ShouldBe(1);
    }

    [TimedTheory]
    [InlineData("https://other.test", "https://other.test", ClientIngestRejection.OriginNotAllowed)]
    [InlineData("null", ClientIngestRejections.OtherOrigin, ClientIngestRejection.OriginNotAllowed)]
    [InlineData(null, ClientIngestRejections.NoOrigin, ClientIngestRejection.OriginMissing)]
    public async Task Post_OriginNotUsable_IsForbiddenAndCounted(string? origin, string counted, ClientIngestRejection reason)
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(origin, "shop-web")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        host.Applications.ShouldBeEmpty();
        host.Rejected[(reason, counted)].ShouldBe(1);
    }

    [TimedFact]
    public async Task Post_NoOriginButAKey_IsAcceptedAsBefore()
    {
        await using var host = await Host.StartAsync(AddKey);

        (await host.PostAsync(origin: null, key: "pk_test")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["key-name"]);
    }

    [TimedTheory]
    [InlineData("https://shop.test")]
    [InlineData("shop:web")]
    [InlineData("shop/web")]
    [InlineData("<b>shop</b>")]
    [InlineData("-shop")]
    [InlineData("~shop.test")]
    [InlineData("tržnica")]
    public async Task Post_InvalidName_IsABadRequest(string app)
    {
        await using var host = await Host.StartAsync();

        (await host.PostAsync(Origin, app)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        host.Applications.ShouldBeEmpty();
        host.Rejected[(ClientIngestRejection.InvalidName, Origin)].ShouldBe(1);
    }

    [TimedFact]
    public async Task Post_BeyondTheNameCap_RefusesNewNamesOnly()
    {
        await using var host = await Host.StartAsync(x => x.MaxFrontendNames = 1);

        (await host.PostAsync(Origin, "first")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, "second")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.PostAsync(Origin, "first")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // An unnamed page on an allowed origin takes no place: the host set that origin up.
        host.Applications.ShouldBe(["first", "first", "~shop.test"]);
        host.Rejected[(ClientIngestRejection.TooManyNames, Origin)].ShouldBe(1);
    }

    [TimedFact]
    public async Task Post_EmptyBatch_TakesNoPlace()
    {
        await using var host = await Host.StartAsync(x => x.MaxFrontendNames = 1);

        (await host.PostAsync(Origin, "forged", events: 0)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, "shop-web")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["shop-web"]);
    }

    [TimedFact]
    public async Task Post_NameSilentForAnHour_GivesItsPlaceToANewOne()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = await Host.StartAsync(x => x.MaxFrontendNames = 1, time);
        (await host.PostAsync(Origin, "forged")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, "shop-web")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        time.Advance(TimeSpan.FromHours(1));

        (await host.PostAsync(Origin, "shop-web")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [TimedFact]
    public async Task Post_NameInAnotherCase_IsTheSameFrontend()
    {
        await using var host = await Host.StartAsync(x => x.MaxFrontendNames = 1);

        (await host.PostAsync(Origin, "Shop-Web")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, "shop-web")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe(["shop-web", "shop-web"]);
    }

    [TimedFact]
    public async Task Preflight_OwnHostNotAllowed_IsCountedAndGetsNoGrant()
    {
        // A browser preflights only a cross-origin post, so the own host here is another scheme or a proxied address.
        await using var host = await Host.StartAsync();

        var response = await host.PreflightAsync(OwnOrigin);

        response.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
        host.Rejected.ShouldHaveSingleItem().Key.ShouldBe((ClientIngestRejection.OriginNotAllowed, OwnOrigin));
    }

    [TimedFact]
    public async Task Map_InsideRouteGroups_RecordsThePathTheScriptTagUses()
    {
        await using var host = await Host.StartAsync(map: x => x.MapGroup("/api").MapGroup("v1").MapWarpClientObservability());

        // Routing builds the endpoints at the first request, as the dashboard's own read of the path is one.
        await host.GetAsync("/");
        var path = host.Frontends.IngestPath;

        path.ShouldBe("/api/v1/warp/ingest");
        (await host.GetAsync($"{path}/client.js")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Preflight_OriginNotAllowed_IsCountedAndGetsNoGrant()
    {
        await using var host = await Host.StartAsync();

        var refused = await host.PreflightAsync("https://other.test");
        var allowed = await host.PreflightAsync(Origin);

        refused.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
        allowed.Headers.GetValues("Access-Control-Allow-Origin").ShouldBe([Origin]);
        host.Rejected.ShouldHaveSingleItem().Key.ShouldBe((ClientIngestRejection.OriginNotAllowed, "https://other.test"));
    }

    [TimedFact]
    public async Task Post_RateLimited_IsCounted()
    {
        await using var host = await Host.StartAsync(x => x.RateLimitPerMinute = 1);
        await host.PostAsync(Origin);

        (await host.PostAsync(Origin)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        host.Rejected[(ClientIngestRejection.RateLimited, Origin)].ShouldBe(1);
    }

    [Theory]
    [InlineData("shop-web", "shop-web")]
    [InlineData("SECRET1", "~shop.test")]
    [InlineData(null, "~shop.test")]
    public async Task Post_WithUrlPatterns_KeepsTheNameUnlessItRepeatsASecret(string? app, string expected)
    {
        await using var host = await Host.StartAsync(x => x.RedactUrl("/success/{key}"));
        var request = new HttpRequestMessage(HttpMethod.Post, Path)
        {
            Content = JsonContent.Create(new { app, events = new[] { new { type = "log", message = "order SECRET1", url = "/success/SECRET1" } } }),
        };
        request.Headers.Add("Origin", "https://shop.test");

        (await host.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.ShouldBe([expected]);
        host.Messages.ShouldBe(["order {key}"]);
    }

    private static void AddKey(WarpClientObservabilityOptions options)
#pragma warning disable CS0618 // Keys keep working, and winning, until they are removed.
        => options.AddIngestKey("key-name", "pk_test");
#pragma warning restore CS0618

    [TimedFact]
    public async Task Post_ApplicationPastItsEventsPerMinute_DropsTheRestUntilTheNextMinute()
    {
        var time = new FakeTimeProvider();
        await using var host = await Host.StartAsync(x => x.MaxEventsPerApplicationPerMinute = 3, time);

        // Two callers' events count against one budget: it is the application's, not the caller's.
        (await host.PostAsync(Origin, app: "shop-web", events: 2)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, app: "shop-web", events: 2)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await host.PostAsync(Origin, app: "blog", events: 1)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.Count(x => string.Equals(x, "shop-web", StringComparison.Ordinal)).ShouldBe(3);
        host.Applications.Count(x => string.Equals(x, "blog", StringComparison.Ordinal)).ShouldBe(1);

        time.Advance(TimeSpan.FromMinutes(1));
        (await host.PostAsync(Origin, app: "shop-web", events: 1)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        host.Applications.Count(x => string.Equals(x, "shop-web", StringComparison.Ordinal)).ShouldBe(4);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly CapturingRecorder _recorder;

        private Host(WebApplication app, CapturingRecorder recorder)
        {
            _app = app;
            _client = app.GetTestClient();
            _recorder = recorder;
        }

        public IReadOnlyList<string?> Messages => [.. _recorder.Records.Select(x => x.Message)];

        public IReadOnlyList<string?> Applications => [.. _recorder.Records.Select(x => x.Application)];

        public ClientFrontends Frontends => _app.Services.GetRequiredService<ClientFrontends>();

        // Reads and empties the counts, so a test asks once.
        public Dictionary<(ClientIngestRejection Reason, string Origin), int> Rejected
            => _app.Services.GetRequiredService<ClientIngestRejections>()
                .Drain()
                .GroupBy(x => (x.Key.Reason, x.Key.Origin))
                .ToDictionary(x => x.Key, x => x.Sum(y => y.Value));

        public static async Task<Host> StartAsync(
            Action<WarpClientObservabilityOptions>? configure = null,
            TimeProvider? time = null,
            Action<WebApplication>? map = null)
        {
            var recorder = new CapturingRecorder();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddRouting();
            builder.Services.AddSingleton(time ?? TimeProvider.System);
            builder.Services.Configure<WarpClientObservabilityOptions>(x =>
            {
                x.AllowOrigin(Origin);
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
            builder.Services.AddSingleton<IClientEventRecorder>(recorder);
            var app = builder.Build();
            if (map is null)
            {
                app.MapWarpClientObservability();
            }
            else
            {
                map(app);
            }

            await app.StartAsync(Ct);

            return new Host(app, recorder);
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _client.SendAsync(request, Ct);

        public Task<HttpResponseMessage> GetAsync(string path) => _client.GetAsync(path, Ct);

        public async Task<HttpResponseMessage> PostAsync(string? origin, string? app = null, string? key = null, string? fetchSite = null, int events = 1)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Path)
            {
                Content = JsonContent.Create(new { app, key, events = Enumerable.Repeat(new { type = "log", message = "x" }, events).ToArray() }),
            };
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            if (fetchSite is not null)
            {
                request.Headers.Add("Sec-Fetch-Site", fetchSite);
            }

            return await _client.SendAsync(request, Ct);
        }

        public async Task<HttpResponseMessage> PreflightAsync(string origin)
        {
            var request = new HttpRequestMessage(HttpMethod.Options, Path);
            request.Headers.Add("Origin", origin);

            return await _client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class CapturingRecorder : IClientEventRecorder
    {
        public List<ClientEventRecord> Records { get; } = [];

        public bool Record(ClientEventRecord record)
        {
            Records.Add(record);

            return true;
        }
    }
}
