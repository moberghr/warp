using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Dashboard;
using Warp.Dashboard.Extensions;
using XunitTestContext = Xunit.TestContext;

namespace Warp.Tests.Admin;

/// <summary>
/// What a caller outside the dashboard's trust boundary can reach: the CSRF request-header guard, the
/// loopback policy's host-name check, and the built-in login's throttle and cookie. Each test starts its own
/// host, because the throttle's state is per host and a test that locks a key out would leak into the next.
/// </summary>
[Trait("Category", "NoDb")]
public class DashboardSecurityTests
{
    private const string RequestHeader = "X-Warp-Request";
    private const string TestIpHeader = "X-Test-Ip";
    private const string BrowserCookie = ".Warp.Login";

    [TimedFact]
    public async Task StateChangingApiCall_WithoutRequestHeader_IsRejected()
    {
        await using var host = await StartAsync(x => x.AddWarpDashboard());

        // Never reaches the handler, which would need Warp's services: the guard answers first.
        using var response = await host.Client.PostAsync("/warp/api/jobs/failed/delete-by-type?type=x", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [TimedFact]
    public async Task StateChangingApiCall_WithRequestHeader_ReachesTheEndpoint()
    {
        await using var host = await StartAsync(x => x.AddWarpDashboard());
        using var request = new HttpRequestMessage(HttpMethod.Post, "/warp/api/does-not-exist");
        request.Headers.Add(RequestHeader, "1");

        using var response = await host.Client.SendAsync(request, Ct);

        // The in-group catch-all answered, so the guard handed the request on to the endpoint.
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [TimedFact]
    public async Task SafeApiCall_WithoutRequestHeader_IsServed()
    {
        await using var host = await StartAsync(x => x.AddWarpDashboard());

        using var response = await host.Client.GetAsync("/warp/api/extensions", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedTheory]
    [InlineData(false, HttpStatusCode.BadRequest)]
    [InlineData(true, HttpStatusCode.NoContent)]
    public async Task ExtensionEndpointMappedWithARequestDelegate_IsGuardedToo(bool sendHeader, HttpStatusCode expected)
    {
        // Endpoint filters never run for a plain RequestDelegate endpoint, which is why the guard wraps the
        // delegate instead.
        await using var host = await StartAsync(x =>
        {
            x.AddWarpDashboard();
            x.AddSingleton<IWarpDashboardExtension, RequestDelegateExtension>();
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/warp/api/ext/raw/ping");
        if (sendHeader)
        {
            request.Headers.Add(RequestHeader, "1");
        }

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(expected);
    }

    [TimedFact]
    public async Task Login_WithoutRequestHeader_IsRejected()
    {
        await using var host = await StartAsync(AddBuiltInLogin);
        using var form = Credentials("admin", "admin");

        using var response = await host.Client.PostAsync("/warp/api/auth/login", form, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [TimedFact]
    public async Task Logout_WithoutRequestHeader_IsRejected()
    {
        await using var host = await StartAsync(AddBuiltInLogin);

        using var response = await host.Client.PostAsync("/warp/api/auth/logout", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [TimedFact]
    public async Task LocalRequests_LoopbackConnectionWithForeignHostName_IsForbidden()
    {
        // DNS rebinding: the attacker's name resolves to 127.0.0.1, so the connection is loopback but the
        // browser sends the attacker's host name.
        await using var host = await StartAsync(x => x.AddWarpDashboard(), x => x.RequireLocalRequests(), StampLoopback);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/warp");
        request.Headers.Host = "attacker.example:5000";

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedTheory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST:5000")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("[::1]:5000")]
    public async Task LocalRequests_LoopbackConnectionWithLoopbackHostName_IsServed(string hostName)
    {
        await using var host = await StartAsync(x => x.AddWarpDashboard(), x => x.RequireLocalRequests(), StampLoopback);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/warp");
        request.Headers.Host = hostName;

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_NonFormBody_Returns400()
    {
        await using var host = await StartAsync(AddBuiltInLogin);
        using var body = new StringContent("{\"username\":\"admin\"}", System.Text.Encoding.UTF8, "application/json");

        using var response = await PostLoginAsync(host.Client, body);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [TimedFact]
    public async Task Login_AlwaysSetsASecureCookie()
    {
        await using var host = await StartAsync(AddBuiltInLogin);

        using var response = await LoginAsync(host.Client, "admin", "admin");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("Set-Cookie").First().ShouldContain("secure", Case.Insensitive);
    }

    [TimedFact]
    public async Task Login_RepeatedFailuresForOneUsername_AreThrottledFromAnyAddress()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // The right password does not help: the validator is not even asked while the username is locked out.
        using var response = await LoginAsync(host.Client, "ADMIN", "admin", ip: "10.0.0.3");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [TimedFact]
    public async Task Login_RepeatedFailuresFromOneAddress_AreThrottledForAnyUsername()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_Success_ClearsTheCount()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var response = await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedFact]
    public async Task Login_Success_DoesNotResetTheAddressBudget()
    {
        // One valid account must not let an address clear its count between guesses at other usernames.
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "carol", "wrong", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_AttemptsRefusedForTheirUsername_DoNotChargeTheAddress()
    {
        // Behind a NAT one address is everyone's: retrying a locked-out username must not lock them all out.
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        for (var i = 0; i < 3; i++)
        {
            (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        }

        using var response = await LoginAsync(host.Client, "carol", "wrong", ip: "10.0.0.3");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedFact]
    public async Task Login_LockoutEscalatesAndExpires()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var time = host.App.Services.GetRequiredService<FakeTimeProvider>();

        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        time.Advance(TimeSpan.FromSeconds(30));

        // The first lockout is over; the next failure doubles it.
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        time.Advance(TimeSpan.FromSeconds(30));
        using var locked = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1");
        locked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        locked.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));

        time.Advance(TimeSpan.FromSeconds(30));
        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_TrackingTableFullOfLockouts_KeepsTheLockoutsAndLetsNewCallersThrough()
    {
        // Two keys fit and both lock out on their first failure. A third caller cannot be tracked without
        // evicting a lockout (which would let an attacker clear one by spraying keys) or refusing everyone new
        // (which would let an attacker shut the login by filling the table). It goes untracked instead.
        await using var host = await StartAsync(AddTinyThrottleTable, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3")).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var response = await LoginAsync(host.Client, "alice", "admin", ip: "10.0.0.4");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_IPv6AddressesInOneSlash64_ShareOneBudget()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        (await LoginAsync(host.Client, "alice", "wrong", ip: "2001:db8:1:2::1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "2001:db8:1:2::ffff")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "carol", "wrong", ip: "2001:db8:1:2:abcd::9");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_SignsInWhileItsUsernameIsRefusedElsewhere()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_IsCountedApartFromOtherCallers()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.1");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var refused = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: browser);
        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));

        // Counted apart: neither the username's count nor the address's was charged.
        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_SuccessClearsTheCount()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.1");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // The browser's success resets the ordinary username count too, not only its own: after it, a caller without the
    // cookie starts from nothing. Every attempt comes from its own address, so the address count decides nothing.
    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_SuccessClearsTheUsernameCount()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.9", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var response = await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.3");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // The lifetime from below: a second before its thirtieth day the cookie still names a browser that signed in.
    [TimedFact]
    public async Task Login_BrowserCookieJustUnderThirtyDaysOld_IsStillCountedApart()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        host.App.Services.GetRequiredService<FakeTimeProvider>().Advance(TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1));
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_IsNotCountedByItsAddress()
    {
        // Several callers can share one address (a proxy without forwarded headers, a NAT).
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.1");
        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedTheory]
    [InlineData("alice", "issued-for-admin")]
    [InlineData("ADMIN", "issued-for-admin")]
    [InlineData("admin", "altered")]
    [InlineData("admin", "not-base64")]
    [InlineData("admin", "empty")]
    public async Task Login_BrowserCookieNotValidForTheUsername_IsCountedByUsername(string username, string cookieKind)
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        var cookie = cookieKind switch
        {
            "altered" => Alter(browser),
            "not-base64" => BrowserCookie + "=***",
            "empty" => BrowserCookie + "=",
            _ => browser,
        };
        (await LoginAsync(host.Client, username, "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, username, "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, username, "admin", ip: "10.0.0.3", cookie: cookie);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [TimedFact]
    public async Task Login_BrowserCookieOlderThanThirtyDays_IsCountedByUsername()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        host.App.Services.GetRequiredService<FakeTimeProvider>().Advance(TimeSpan.FromDays(30));
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_BrowserCookieFromAnotherKeyRing_IsCountedByUsername()
    {
        await using var issuer = await StartAsync(AddThrottledLoginWithOwnKeys, pipeline: StampIpFromHeader);
        await using var host = await StartAsync(AddThrottledLoginWithOwnKeys, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(issuer.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Logout_KeepsTheBrowserCookie()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/warp/api/auth/logout");
        request.Headers.Add(RequestHeader, "1");
        request.Headers.Add(TestIpHeader, "10.0.0.9");
        request.Headers.Add("Cookie", browser);

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];
        setCookies.ShouldNotContain(x => x.StartsWith(BrowserCookie + "=", StringComparison.Ordinal));
    }

    [TimedFact]
    public async Task Login_Success_SetsTheBrowserCookieSecureHttpOnlyStrictAndUnderThePrefix()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1");

        var cookie = response.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith(BrowserCookie + "=", StringComparison.Ordinal));
        cookie.ShouldContain("secure", Case.Insensitive);
        cookie.ShouldContain("httponly", Case.Insensitive);
        cookie.ShouldContain("samesite=strict", Case.Insensitive);
        cookie.ShouldContain("path=/warp", Case.Insensitive);
    }

    [TimedFact]
    public async Task Login_BrowsersThatSignedInBefore_ShareOneCountPerUsername()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var first = await SignInAsync(host.Client, ip: "10.0.0.1");
        var second = await SignInAsync(host.Client, ip: "10.0.0.2");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: first)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2", cookie: second)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: first);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [TimedFact]
    public async Task Login_AttemptsWithoutTheBrowserCookie_DoNotCountForBrowsersThatSignedInBefore()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.3")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        // Both of the two attempts are still there.
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.9", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var response = await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.9", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedFact]
    public async Task Login_SignedInTableFullOfLockouts_KeepsTheLockoutsAndLetsNewUsernamesThrough()
    {
        await using var host = await StartAsync(AddTinyThrottleTableForAnyUsername, pipeline: StampIpFromHeader);
        var alice = await SignInAsync(host.Client, ip: "10.0.0.1", username: "alice");
        var bob = await SignInAsync(host.Client, ip: "10.0.0.1", username: "bob");
        var carol = await SignInAsync(host.Client, ip: "10.0.0.1", username: "carol");
        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1", cookie: alice)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.1", cookie: bob)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "carol", "wrong", ip: "10.0.0.1", cookie: carol)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await LoginAsync(host.Client, "carol", "admin", ip: "10.0.0.1", cookie: carol)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var response = await LoginAsync(host.Client, "alice", "admin", ip: "10.0.0.1", cookie: alice);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_SuccessLeavesTheAddressCountAlone()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "alice", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await LoginAsync(host.Client, "bob", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "carol", "wrong", ip: "10.0.0.1");

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_SuccessWithoutTheBrowserCookie_ClearsTheSignedInCount()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.9");
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.9", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.9", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.9", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedTheory]
    [InlineData("admin")]
    [InlineData("soon\nadmin")]
    [InlineData("")]
    public async Task Login_BrowserCookieWithUnexpectedContent_IsCountedByUsername(string payload)
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var protector = host.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(WarpDashboardKnownBrowser.Purpose);
        var cookie = BrowserCookie + "=" + WebEncoders.Base64UrlEncode(protector.Protect(System.Text.Encoding.UTF8.GetBytes(payload)));
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: cookie);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [TimedFact]
    public async Task Login_ThrottleDisabled_BrowserCookieChangesNothing()
    {
        await using var host = await StartAsync(AddUnthrottledLogin, pipeline: StampIpFromHeader);
        var browser = await SignInAsync(host.Client, ip: "10.0.0.1");
        for (var i = 0; i < 3; i++)
        {
            (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1", cookie: browser)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.1", cookie: browser);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_BrowserThatSignedInBefore_SuccessRenewsTheCookie()
    {
        await using var host = await StartAsync(AddThrottledLogin, pipeline: StampIpFromHeader);
        var time = host.App.Services.GetRequiredService<FakeTimeProvider>();
        var first = await SignInAsync(host.Client, ip: "10.0.0.9");
        time.Advance(TimeSpan.FromDays(20));
        using var renewal = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.9", cookie: first);
        var renewed = BrowserCookieOf(renewal);
        time.Advance(TimeSpan.FromDays(20));
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "wrong", ip: "10.0.0.2")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: first)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        using var response = await LoginAsync(host.Client, "admin", "admin", ip: "10.0.0.3", cookie: renewed);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [TimedFact]
    public async Task Login_OverlongUsername_Returns400()
    {
        await using var host = await StartAsync(AddBuiltInLogin);

        using var response = await LoginAsync(host.Client, new string('a', 257), "admin");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static CancellationToken Ct => XunitTestContext.Current.CancellationToken;

    private static void AddBuiltInLogin(IServiceCollection services)
        => services.AddWarpDashboard().AddBuiltInLogin<TestCredentialValidator>();

    // Two attempts before the first lockout; registered on a fake clock so expiry is driven by the test.
    private static void AddThrottledLogin(IServiceCollection services)
    {
        services.AddSingleton(new FakeTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton<TimeProvider>(x => x.GetRequiredService<FakeTimeProvider>());
        services.AddWarpDashboard().AddBuiltInLogin<TestCredentialValidator>(x => x.Throttling.FreeAttempts = 2);
    }

    private static void AddUnthrottledLogin(IServiceCollection services)
        => services.AddWarpDashboard().AddBuiltInLogin<TestCredentialValidator>(x => x.Throttling.Enabled = false);

    // Each host its own throwaway key ring, as with instances that do not share Data Protection keys.
    private static void AddThrottledLoginWithOwnKeys(IServiceCollection services)
    {
        AddThrottledLogin(services);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
    }

    private static void AddTinyThrottleTable(IServiceCollection services)
    {
        services.AddSingleton(new FakeTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton<TimeProvider>(x => x.GetRequiredService<FakeTimeProvider>());
        services.AddWarpDashboard().AddBuiltInLogin<TestCredentialValidator>(x =>
        {
            x.Throttling.FreeAttempts = 1;
            x.Throttling.MaxTrackedKeys = 2;
        });
    }

    private static void AddTinyThrottleTableForAnyUsername(IServiceCollection services)
    {
        services.AddSingleton(new FakeTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton<TimeProvider>(x => x.GetRequiredService<FakeTimeProvider>());
        services.AddWarpDashboard().AddBuiltInLogin<AnyUsernameValidator>(x =>
        {
            x.Throttling.FreeAttempts = 1;
            x.Throttling.MaxTrackedKeys = 2;
        });
    }

    private static void StampLoopback(WebApplication app)
        => app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next(context);
        });

    private static void StampIpFromHeader(WebApplication app)
        => app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[TestIpHeader].ToString());
            await next(context);
        });

    private static async Task<TestHost> StartAsync(
        Action<IServiceCollection> services,
        Action<WarpDashboardEndpointConventionBuilder>? gate = null,
        Action<WebApplication>? pipeline = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        services(builder.Services);

        var app = builder.Build();
        pipeline?.Invoke(app);

        if (app.Services.GetService<IAuthenticationSchemeProvider>() != null)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        var warp = app.MapWarpDashboard("/warp");
        gate?.Invoke(warp);

        await app.StartAsync(Ct);

        var server = app.GetTestServer();

        return new TestHost(app, new HttpClient(server.CreateHandler()) { BaseAddress = server.BaseAddress });
    }

    private static FormUrlEncodedContent Credentials(string username, string password)
        => new([
            new KeyValuePair<string, string>("username", username),
            new KeyValuePair<string, string>("password", password),
        ]);

    private static async Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password, string? ip = null, string? cookie = null)
    {
        using var form = Credentials(username, password);

        return await PostLoginAsync(client, form, ip, cookie);
    }

    // Signs in and returns the browser cookie the login set, as a Cookie header value.
    private static async Task<string> SignInAsync(HttpClient client, string ip, string username = "admin")
    {
        using var response = await LoginAsync(client, username, "admin", ip);

        return BrowserCookieOf(response);
    }

    private static string BrowserCookieOf(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return response.Headers.GetValues("Set-Cookie")
            .Single(x => x.StartsWith(BrowserCookie + "=", StringComparison.Ordinal))
            .Split(';')[0];
    }

    private static string Alter(string cookie)
    {
        var at = cookie.Length / 2;
        var replacement = cookie[at] == 'A' ? 'B' : 'A';

        return string.Concat(cookie.AsSpan(0, at), replacement.ToString(), cookie.AsSpan(at + 1));
    }

    private static async Task<HttpResponseMessage> PostLoginAsync(HttpClient client, HttpContent body, string? ip = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/warp/api/auth/login") { Content = body };
        request.Headers.Add(RequestHeader, "1");
        if (ip != null)
        {
            request.Headers.Add(TestIpHeader, ip);
        }

        if (cookie != null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await client.SendAsync(request, Ct);
    }

    private sealed class AnyUsernameValidator : IWarpCredentialValidator
    {
        public Task<bool> ValidateAsync(string username, string password)
            => Task.FromResult(string.Equals(password, "admin", StringComparison.Ordinal));
    }

    private sealed class RequestDelegateExtension : IWarpDashboardExtension
    {
        public string Name => "raw";

        public System.Reflection.Assembly ResourceAssembly => typeof(RequestDelegateExtension).Assembly;

        public string ResourceNamespace => "none";

        public DashboardExtensionManifest GetManifest() => new() { Name = Name, ScriptUrl = string.Empty };

        public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapPost("ping", Ping);

        private static Task Ping(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;

            return Task.CompletedTask;
        }
    }

    private sealed class TestHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;

        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }
}
