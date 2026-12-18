using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Dashboard;
using Warp.Dashboard.Push;
using Warp.Tests.Observability;
using XunitTestContext = Xunit.TestContext;

namespace Warp.Tests.Admin;

/// <summary>
/// How the dashboard behaves when no authorization policy gates it, and the response headers it sends: the
/// startup warning and how a host silences it, the host-name check on loopback connections (shell, assets, API
/// and hub), AllowedHosts, the framing and nosniff headers, and the built-in login combined with
/// <c>RequireLocalRequests()</c>.
/// </summary>
[Trait("Category", "NoDb")]
public class DashboardOpenAccessTests
{
    private const string ApiProbe = "/warp/api/extensions";
    private const string NegotiatePath = "/warp/api/hub/negotiate?negotiateVersion=1";
    private const string HostPolicy = "WarpDashboard";
    private const string AdminClaim = "warp-admin";

    [TimedFact]
    public async Task MapWarpDashboard_NoGateOutsideDevelopment_LogsOneWarning()
    {
        await using var host = await StartAsync(new HostShape());

        var warnings = await host.WarningsAfterRequestsAsync();

        warnings.Count.ShouldBe(1);
        warnings[0].ShouldContain("/warp");
        warnings[0].ShouldContain("RequireAuthorization");
        warnings[0].ShouldContain("AddBuiltInLogin");
        warnings[0].ShouldContain("RequireLocalRequests");
        warnings[0].ShouldContain("AllowAnonymous");
        warnings[0].ShouldContain("/docs/operations/dashboard-auth");
    }

    [TimedFact]
    public async Task MapWarpDashboard_NoGateInDevelopment_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape { Environment = Environments.Development });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task MapWarpDashboard_HostPolicy_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape { Services = AddHostIdentity, Gate = x => x.RequireAuthorization(HostPolicy) });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task MapWarpDashboard_LocalRequests_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape { Services = x => x.AddWarpDashboard(), Gate = x => x.RequireLocalRequests() });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task MapWarpDashboard_BuiltInLogin_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task MapWarpDashboard_AllowAnonymous_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape { Gate = x => x.AllowAnonymous() });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task MapWarpDashboard_FallbackPolicy_LogsNoWarning()
    {
        await using var host = await StartAsync(new HostShape
        {
            Services = x =>
            {
                AddHostIdentity(x);
                x.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireClaim(AdminClaim).Build());
            },
        });

        (await host.WarningsAfterRequestsAsync()).ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("GET", "/warp")]
    [InlineData("GET", "/warp/favicon.svg")]
    [InlineData("GET", ApiProbe)]
    [InlineData("POST", NegotiatePath)]
    public async Task NoGate_LoopbackConnectionWithAnotherHostName_IsForbidden(string method, string path)
    {
        await using var host = await StartAsync(new HostShape { Push = true, RemoteIp = IPAddress.Loopback });

        var response = await host.SendAsync(method, path, "dashboard.example:5104");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedTheory]
    [InlineData("GET", "/warp")]
    [InlineData("GET", "/warp/favicon.svg")]
    [InlineData("GET", ApiProbe)]
    [InlineData("POST", NegotiatePath)]
    public async Task NoGate_LoopbackConnectionWithALoopbackHostName_IsServed(string method, string path)
    {
        await using var host = await StartAsync(new HostShape { Push = true, RemoteIp = IPAddress.Loopback });

        var response = await host.SendAsync(method, path, "localhost:5104");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedTheory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST:80")]
    [InlineData("127.0.0.1:5104")]
    [InlineData("127.9.8.7")]
    [InlineData("[::1]:5104")]
    public async Task NoGate_LoopbackHostNames_AreServed(string hostName)
    {
        await using var host = await StartAsync(new HostShape { RemoteIp = IPAddress.Loopback });

        var response = await host.SendAsync("GET", ApiProbe, hostName);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task NoGate_IPv4MappedLoopbackConnectionWithAnotherHostName_IsForbidden()
    {
        await using var host = await StartAsync(new HostShape { RemoteIp = IPAddress.Loopback.MapToIPv6() });

        var response = await host.SendAsync("GET", ApiProbe, "dashboard.example");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedFact]
    public async Task NoGate_RemoteConnectionWithAnyHostName_IsServed()
    {
        await using var host = await StartAsync(new HostShape { RemoteIp = IPAddress.Parse("10.1.2.3") });

        var response = await host.SendAsync("GET", ApiProbe, "dashboard.example");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task NoGate_AllowAnonymous_StillChecksTheHostName()
    {
        await using var host = await StartAsync(new HostShape { RemoteIp = IPAddress.Loopback, Gate = x => x.AllowAnonymous() });

        var response = await host.SendAsync("GET", ApiProbe, "dashboard.example");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedTheory]
    [InlineData("warp.internal:5104", HttpStatusCode.OK)]
    [InlineData("api.apps.internal", HttpStatusCode.OK)]
    [InlineData("other.example", HttpStatusCode.BadRequest)]
    public async Task NoGate_HostNameListedInAllowedHosts_IsServed(string hostName, HttpStatusCode expected)
    {
        // Host filtering itself answers 400 to a name outside the list, before the dashboard sees it.
        await using var host = await StartAsync(new HostShape { RemoteIp = IPAddress.Loopback, AllowedHosts = "warp.internal;*.apps.internal;localhost" });

        var response = await host.SendAsync("GET", ApiProbe, hostName);

        response.StatusCode.ShouldBe(expected);
    }

    [TimedFact]
    public async Task HostPolicy_LoopbackConnectionWithAnotherHostName_IsLeftToThePolicy()
    {
        // A reverse proxy on the same machine that keeps the public Host and has no forwarded headers arrives over
        // loopback with that name; the host's policy, not the host-name check, decides.
        await using var host = await StartAsync(new HostShape
        {
            Services = AddHostIdentity,
            Gate = x => x.RequireAuthorization(HostPolicy),
            Pipeline = MapSignIn,
            RemoteIp = IPAddress.Loopback,
        });
        var signIn = await host.SendAsync("GET", "/signin", "dashboard.example");
        var cookie = signIn.Headers.GetValues("Set-Cookie").First().Split(';')[0];

        var response = await host.SendAsync("GET", ApiProbe, "dashboard.example", cookie);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Shell_Response_AllowsOnlySameOriginFramingAndForbidsSniffing()
    {
        await using var host = await StartAsync(new HostShape());

        var response = await host.SendAsync("GET", "/warp", "localhost");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("Content-Security-Policy").ShouldBe(["frame-ancestors 'self'"]);
        response.Headers.GetValues("X-Frame-Options").ShouldBe(["SAMEORIGIN"]);
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
    }

    [TimedFact]
    public async Task Shell_HostContentSecurityPolicy_IsKeptBesideTheFramingPolicy()
    {
        await using var host = await StartAsync(new HostShape
        {
            Pipeline = x => x.Use(async (context, next) =>
            {
                context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; report-uri /reports/frame-ancestors";
                await next(context);
            }),
        });

        var response = await host.SendAsync("GET", "/warp", "localhost");

        response.Headers.GetValues("Content-Security-Policy").ShouldBe(["default-src 'self'; report-uri /reports/frame-ancestors", "frame-ancestors 'self'"], ignoreOrder: true);
        response.Headers.GetValues("X-Frame-Options").ShouldBe(["SAMEORIGIN"]);
    }

    [TimedTheory]
    [InlineData("X-Frame-Options", "DENY")]
    [InlineData("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'")]
    public async Task Shell_HostFramingAnswer_IsTheOnlyOne(string header, string value)
    {
        await using var host = await StartAsync(new HostShape
        {
            Pipeline = x => x.Use(async (context, next) =>
            {
                context.Response.Headers[header] = value;
                await next(context);
            }),
        });

        var response = await host.SendAsync("GET", "/warp", "localhost");

        response.Headers.GetValues(header).ShouldBe([value]);
        response.Headers.Contains(string.Equals(header, "X-Frame-Options", StringComparison.Ordinal) ? "Content-Security-Policy" : "X-Frame-Options").ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData("GET", "/warp/favicon.svg")]
    [InlineData("GET", ApiProbe)]
    [InlineData("GET", "/warp/api/does-not-exist")]
    [InlineData("POST", NegotiatePath)]
    public async Task Responses_UnderThePrefix_CarryNoSniff(string method, string path)
    {
        await using var host = await StartAsync(new HostShape { Push = true });

        var response = await host.SendAsync(method, path, "localhost");

        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
    }

    [TimedFact]
    public async Task BuiltInLoginWithLocalRequests_RemoteCaller_IsForbidden()
    {
        // TestServer leaves the remote address null, which the local-requests policy reads as not local.
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin, Gate = x => x.RequireLocalRequests() });

        var response = await host.SendAsync("GET", "/warp", "localhost");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedTheory]
    [InlineData("GET", "/warp/api/auth/status")]
    [InlineData("POST", "/warp/api/auth/login")]
    [InlineData("POST", "/warp/api/auth/logout")]
    public async Task BuiltInLoginWithLocalRequests_RemoteCallerOnTheLoginEndpoints_IsForbidden(string method, string path)
    {
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin, Gate = x => x.RequireLocalRequests() });

        var response = await host.SendAsync(method, path, "localhost");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedFact]
    public async Task BuiltInLoginWithLocalRequests_LocalCallerOnTheStatusEndpoint_IsAnswered()
    {
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin, Gate = x => x.RequireLocalRequests(), RemoteIp = IPAddress.Loopback });

        var response = await host.SendAsync("GET", "/warp/api/auth/status", "localhost");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task BuiltInLoginWithLocalRequests_LocalCallerWithoutCookie_MustSignIn()
    {
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin, Gate = x => x.RequireLocalRequests(), RemoteIp = IPAddress.Loopback });

        var shell = await host.SendAsync("GET", "/warp", "localhost");
        var api = await host.SendAsync("GET", ApiProbe, "localhost");

        (await shell.Content.ReadAsStringAsync(XunitTestContext.Current.CancellationToken)).ShouldContain("window.hasBuiltInLogin = true");
        api.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedFact]
    public async Task BuiltInLoginWithLocalRequests_LocalCallerSignedIn_IsServed()
    {
        await using var host = await StartAsync(new HostShape { Services = AddBuiltInLogin, Gate = x => x.RequireLocalRequests(), RemoteIp = IPAddress.Loopback });
        var login = await host.LoginAsync();
        var cookie = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];

        var response = await host.SendAsync("GET", ApiProbe, "localhost", cookie);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedTheory]
    [InlineData("10.1.2.3:5555", HttpStatusCode.Forbidden)]
    [InlineData("not-an-address", HttpStatusCode.Forbidden)]
    [InlineData("127.0.0.1:5555", HttpStatusCode.OK)]
    [InlineData("[::1]:5555", HttpStatusCode.OK)]
    public async Task LocalRequests_ForwardedLoopbackAddress_IsLocalOnlyWhenTheForwardingHopWas(string originalFor, HttpStatusCode expected)
    {
        // X-Original-For is where forwarded-headers processing keeps the connection's own address after replacing
        // it with a forwarded one.
        await using var host = await StartAsync(new HostShape { Services = x => x.AddWarpDashboard(), Gate = x => x.RequireLocalRequests(), RemoteIp = IPAddress.Loopback });

        var response = await host.SendAsync("GET", ApiProbe, "localhost", headers: [new("X-Original-For", originalFor)]);

        response.StatusCode.ShouldBe(expected);
    }

    [TimedFact]
    public async Task Hub_ClosesConnectionsWhenTheirAuthenticationExpires()
    {
        await using var host = await StartAsync(new HostShape { Push = true });

        var hubEndpoints = ((IEndpointRouteBuilder)host.App).DataSources
            .SelectMany(x => x.Endpoints)
            .Select(x => x.Metadata.GetMetadata<HttpConnectionDispatcherOptions>())
            .OfType<HttpConnectionDispatcherOptions>()
            .ToList();

        hubEndpoints.ShouldNotBeEmpty();
        hubEndpoints.ShouldAllBe(x => x.CloseOnAuthenticationExpiration);
    }

    private static void AddBuiltInLogin(IServiceCollection services)
        => services.AddWarpDashboard().AddBuiltInLogin<TestCredentialValidator>();

    private static void AddHostIdentity(IServiceCollection services)
    {
        services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(x =>
            {
                x.LoginPath = "/login";
                x.AccessDeniedPath = "/denied";
            });

        services
            .AddAuthorizationBuilder()
            .AddPolicy(HostPolicy, x => x.RequireClaim(AdminClaim));
    }

    private static void MapSignIn(WebApplication app)
        => app.MapGet("/signin", async (HttpContext context) =>
        {
            var identity = new ClaimsIdentity([new Claim(AdminClaim, "true")], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

            return Results.Ok();
        }).AllowAnonymous();

    private static async Task<TestHost> StartAsync(HostShape shape)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = shape.Environment });
        builder.WebHost.UseTestServer();
        if (shape.AllowedHosts != null)
        {
            builder.Configuration["AllowedHosts"] = shape.AllowedHosts;
        }

        var logs = new CapturingLoggerProvider();
        builder.Logging.AddProvider(logs);

        if (shape.Push)
        {
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<IDashboardPushMarker, DashboardPushMarker>();
        }

        shape.Services?.Invoke(builder.Services);

        var app = builder.Build();
        if (shape.RemoteIp is { } remoteIp)
        {
            app.Use(async (context, next) =>
            {
                context.Connection.RemoteIpAddress = remoteIp;
                await next(context);
            });
        }

        shape.Pipeline?.Invoke(app);

        // Wired explicitly, and after the pipeline callbacks, so a stamped remote address reaches the policy.
        if (shape.Services != null)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        var warp = app.MapWarpDashboard("/warp");
        shape.Gate?.Invoke(warp);

        await app.StartAsync(XunitTestContext.Current.CancellationToken);

        var server = app.GetTestServer();

        // Not TestServer.CreateClient(): that follows redirects, and a challenge's redirect is an answer here.
        return new TestHost(app, new HttpClient(server.CreateHandler()) { BaseAddress = server.BaseAddress }, logs);
    }

    private sealed class HostShape
    {
        public string Environment { get; init; } = Environments.Production;

        public Action<IServiceCollection>? Services { get; init; }

        public Action<WarpDashboardEndpointConventionBuilder>? Gate { get; init; }

        public Action<WebApplication>? Pipeline { get; init; }

        public IPAddress? RemoteIp { get; init; }

        public string? AllowedHosts { get; init; }

        public bool Push { get; init; }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly CapturingLoggerProvider _logs;

        public TestHost(WebApplication app, HttpClient client, CapturingLoggerProvider logs)
        {
            _app = app;
            _client = client;
            _logs = logs;
        }

        public WebApplication App => _app;

        // Routing builds the endpoints, and so settles the warning, on the first request; two make "once" visible.
        public async Task<List<string>> WarningsAfterRequestsAsync()
        {
            await SendAsync("GET", ApiProbe, "localhost");
            await SendAsync("GET", "/warp", "localhost");

            var warnings = _logs.Logs
                .Where(x => x.Level == LogLevel.Warning)
                .Where(x => x.Message.Contains("Warp dashboard", StringComparison.Ordinal))
                .Select(x => x.Message);

            return [.. warnings];
        }

        public async Task<HttpResponseMessage> SendAsync(string method, string path, string hostName, string? cookie = null, KeyValuePair<string, string>[]? headers = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Host = hostName;
            request.Headers.Add("X-Warp-Request", "1");
            if (HttpMethods.IsPost(method))
            {
                request.Content = new ByteArrayContent([]);
            }

            if (cookie != null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            foreach (var header in headers ?? [])
            {
                request.Headers.Add(header.Key, header.Value);
            }

            return await _client.SendAsync(request, XunitTestContext.Current.CancellationToken);
        }

        public async Task<HttpResponseMessage> LoginAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/warp/api/auth/login");
            request.Headers.Host = "localhost";
            request.Headers.Add("X-Warp-Request", "1");
            request.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("username", "admin"),
                new KeyValuePair<string, string>("password", "admin"),
            ]);

            return await _client.SendAsync(request, XunitTestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
