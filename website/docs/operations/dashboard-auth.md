---
sidebar_position: 3
---

# Dashboard Authorization

The dashboard is a set of routed endpoints, so you gate it the way you gate any other part of your app — with ASP.NET Core authorization. `MapWarpDashboard` returns an endpoint builder covering the SPA shell, the REST API and the SignalR hub, so one call protects all three:

```csharp
app.MapWarpDashboard("/warp").RequireAuthorization("WarpDashboard");
```

:::warning The default is open
With no convention applied, the dashboard is open to anyone who can reach the application. The quick start's
`app.MapWarpDashboard("/warp")` is for local use; gate the dashboard before you deploy it.
:::

**There are no roles.** Whoever can open the dashboard can do everything it offers: delete and requeue jobs,
cancel jobs and batches, pause servers and worker groups, edit concurrency and rate limits, trigger, disable and
delete recurring jobs, redeliver webhooks, and edit SLOs and boards. Grant access to the dashboard only to people
who may make those changes.

Outside the Development environment, a dashboard mapped with no gate logs one warning naming the ways to gate
it. It appears when the application handles its first request (that is when the dashboard's endpoints are
built), not while the host starts. A gate is a policy of yours, the built-in login, `RequireLocalRequests()`, or a fallback
authorization policy. If the dashboard is meant to be open, say so and the warning stops:

```csharp
app.MapWarpDashboard("/warp").AllowAnonymous();
```

Handing the decision to ASP.NET is what makes the two kinds of "no" behave differently: a signed-out visitor is **challenged**, so they reach your sign-in page, while a signed-in visitor who lacks the permission is **forbidden** (403, or your `AccessDeniedPath`). Your authorization requirements are also `async`, so a permission check that reads the database is an ordinary `await`.

## Choosing a shape

| Your situation | What to write |
|---|---|
| Local development, no gate | `app.MapWarpDashboard("/warp");` |
| Open on purpose (no warning) | `app.MapWarpDashboard("/warp").AllowAnonymous();` |
| The app already has an identity system | `app.MapWarpDashboard("/warp").RequireAuthorization("YourPolicy");` |
| No identity system — want a login page | `AddWarpDashboard().AddBuiltInLogin<T>()` + `.RequireWarpDashboardLogin()` |
| Localhost only | `AddWarpDashboard()` + `.RequireLocalRequests()` |

## Gating on your own policy

Nothing from Warp is needed — the dashboard endpoints take your policy like any other endpoint:

```csharp
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/denied";
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("WarpDashboard", policy => policy.RequireRole("Admin"));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapWarpDashboard("/warp").RequireAuthorization("WarpDashboard");
```

A permission that lives in your database becomes an authorization handler — natively async, unit-testable, and identical to how the rest of your app is gated:

```csharp
public class WarpDashboardHandler : AuthorizationHandler<WarpDashboardRequirement>
{
    private readonly IPermissionService _permissions;

    public WarpDashboardHandler(IPermissionService permissions) => _permissions = permissions;

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        WarpDashboardRequirement requirement)
    {
        if (await _permissions.HasAsync(context.User, "warp.dashboard"))
        {
            context.Succeed(requirement);
        }
    }
}
```

:::important Pipeline order
`UseAuthentication()` and `UseAuthorization()` must be in the pipeline. If you call neither explicitly, `WebApplication` adds them for you when the matching services are registered — but it inserts them ahead of your own middleware, so call them yourself if any middleware of yours needs to run first.
:::

### XHR and expired sessions

The dashboard is a single-page app that talks to `/warp/api/...` over XHR. A challenge answered with a redirect to an identity provider is not something a `fetch` can follow, so configure your scheme to answer API paths with a status code — the standard pattern for an app that serves both pages and APIs:

```csharp
.AddCookie(options =>
{
    options.LoginPath = "/login";
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/warp/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});
```

The dashboard handles the rest. Every API response carries an `X-Warp-Api` header, so the SPA can tell "the
Warp API answered" from "something intercepted this call and returned its own 200" — a sign-in redirect the
browser transparently followed. On that, on a 401, or on a request killed outright by CORS (which is how a
cross-origin challenge presents), it reloads **once**, turning the dead XHR back into a navigation your
challenge can act on. A 403 deliberately does not trigger it: the caller is signed in and forbidden, so a
re-challenge would return the same answer and loop.

## Built-in login

Warp can serve its own login page — no identity system needed. It registers a real cookie authentication scheme, so sessions, expiry and sign-out are ASP.NET's, not a bespoke cookie.

```csharp
builder.Services.AddWarpDashboard().AddBuiltInLogin<MyCredentialValidator>();

var app = builder.Build();

app.MapWarpDashboard("/warp").RequireWarpDashboardLogin();
```

Registering the built-in login **gates the dashboard on its own** — `RequireWarpDashboardLogin()` is
explicit rather than required, and applying it twice is harmless. Otherwise the half-configured shape
(services registered, convention forgotten) would compile, render a login page, and serve every API route
anonymously.

If you apply a policy of your own — `.RequireAuthorization("YourPolicy")` — it **replaces** the built-in login
rather than stacking on top of it, and the SPA stops offering the login form. Requiring both would turn away a
caller who satisfies your policy for lacking a Warp cookie your setup gives them no way to obtain.
The login's own endpoints (`auth/login`, `auth/status`, `auth/logout`) stay mapped and anonymous while
`AddBuiltInLogin<T>()` is registered, and `auth/login` still checks passwords with your validator. When your
policy has taken over, remove the `AddBuiltInLogin<T>()` call so they are not mapped at all.

`.RequireLocalRequests()` is different: it says where the dashboard may be reached from, not who the caller is,
so with the built-in login **both apply**. A local caller signs in; a remote caller gets 403. That includes
the login endpoints themselves: a remote caller cannot sign in or ask whether a session exists.

```csharp
builder.Services.AddWarpDashboard().AddBuiltInLogin<MyCredentialValidator>();

app.MapWarpDashboard("/warp").RequireLocalRequests();   // loopback only, and signed in
```

`AddBuiltInLogin<T>` registers your validator as **Scoped**, so it can inject a `DbContext`:

```csharp
public class MyCredentialValidator : IWarpCredentialValidator
{
    private readonly AppDbContext _db;

    public MyCredentialValidator(AppDbContext db) => _db = db;

    public async Task<bool> ValidateAsync(string username, string password)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Username == username);
        return user != null && BCrypt.Verify(password, user.PasswordHash);
    }
}
```

Compare secrets in constant time. A password hash library's verify call (as above) already does; if your
validator compares a configured password or API key directly, use
`CryptographicOperations.FixedTimeEquals` rather than `==`, which returns as soon as the first character
differs and so leaks how much of a guess was right.

Session lifetime is configurable:

```csharp
builder.Services.AddWarpDashboard().AddBuiltInLogin<MyCredentialValidator>(options =>
{
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.CookiePath = "/warp";   // defaults to the dashboard's route prefix
});
```

The cookie is always marked `Secure`, so the browser only sends it over HTTPS; there is no setting to turn
that off. Browsers treat `http://localhost` as a secure context, so local development over plain HTTP still
works. A dashboard reached over plain HTTP at any other address cannot keep a session: serve it over HTTPS.

### Login throttling

The login endpoint throttles repeated attempts, by caller IP address and by username separately. Each one gets
five attempts; after that it is locked out for 30 seconds, doubling with every further attempt up to 15 minutes.
A locked-out attempt is answered `429 Too Many Requests` with a `Retry-After` header, and your validator is not
called. A successful sign-in clears the username's count and takes back its own attempt from the IP's (clearing
the IP's count would let one valid account reset an address's budget between guesses at other usernames). An
attempt refused for its username is not counted against its IP. Tune it, or turn it off, through the options:

```csharp
builder.Services.AddWarpDashboard().AddBuiltInLogin<MyCredentialValidator>(options =>
{
    options.Throttling.FreeAttempts = 10;
    options.Throttling.LockoutDuration = TimeSpan.FromMinutes(1);
    options.Throttling.MaxLockoutDuration = TimeSpan.FromHours(1);
    options.Throttling.ForgetAfter = TimeSpan.FromMinutes(30);   // quiet time after which the count starts over
    options.Throttling.MaxTrackedKeys = 10_000;                  // bounded; least recently used evicted when full
    // options.Throttling.Enabled = false;
});
```

A browser that has signed in keeps its own attempt count. A successful sign-in also sets a second cookie,
`.Warp.Login`, which lasts 30 days, is renewed at every sign-in and is kept when signing out (`Secure`,
`HttpOnly`, `SameSite=Strict`, on the same path as the login cookie). Attempts from browsers that signed in as
a username within the last 30 days are counted together, with the same limits, apart from everyone else's and
not by address; a successful sign-in clears both of the username's counts. Failed attempts from other callers
therefore do not lock such a browser out, and only browsers that signed in as the username within 30 days use up
the count they share. The cookie is protected with ASP.NET Core Data Protection: an instance that does not share
the key ring of the one that set it does not recognise it. The cookie lasts 30 days whether or not the browser
signs out, and revoking the Data Protection keys (or starting from a new key ring) ends every such cookie at
once.

A browser that has never signed in as the username, or whose cookie has expired or been cleared, is counted by
username and address as described above, so it waits while that username is locked out, for up to
`MaxLockoutDuration` at a time. Other usernames are unaffected. If that matters for your setup, give the
account a less guessable name, raise `FreeAttempts`, or turn the throttle off and attach your own
rate-limiting policy. IPv6 callers are counted per /64, so one subscriber's address block is one budget. The
tracking tables never forget a lockout to make room; when one is full of locked-out keys, a new caller goes
untracked in that table (the other counts still apply) rather than being refused, so filling a table cannot
shut the login for everyone. Usernames over 256 characters and passwords over 1,024 are rejected with `400`
before they reach the throttle or your validator.

The throttle is **in memory and per process**: with several instances behind a load balancer each counts on its
own, and a restart forgets. Behind a reverse proxy, call `UseForwardedHeaders()` so the client's address is
seen; otherwise every caller shares the proxy's address and one budget. For a limit shared across instances,
or any other shape, attach your own [ASP.NET Core rate-limiting](https://learn.microsoft.com/aspnet/core/performance/rate-limit)
policy to the dashboard:

```csharp
app.MapWarpDashboard("/warp").RequireRateLimiting("warp-dashboard");
```

import Screenshot from '@site/src/components/Screenshot';

<Screenshot light="/img/screenshots/11-login.png" dark="/img/screenshots/11-login-dark.png" alt="Login" />

### How it works

1. The REST API and the hub are protected; the SPA shell stays anonymous — the shell *is* the login page, so gating it would challenge the page that collects the credentials
2. The SPA posts credentials to `/warp/api/auth/login`, which calls your validator and signs the user in
3. Warp sets an HTTP-only, `Secure`, `SameSite=Strict` cookie whose expiry is **enforced server-side**
4. API requests carry the cookie; a 401 sends the SPA back to the login form
5. `POST /warp/api/auth/logout` signs the user out

## Localhost only

```csharp
builder.Services.AddWarpDashboard();

var app = builder.Build();

app.MapWarpDashboard("/warp").RequireLocalRequests();
```

A remote caller gets 403 — signing in cannot change the answer, so there is nothing to challenge. This covers the shell, the API and the hub.

A request passes only when it arrives over a loopback connection **and** names a loopback host:
`localhost`, `127.0.0.1` or `[::1]`, on any port. The host check defeats DNS rebinding, where an attacker's
domain is pointed at `127.0.0.1` so that a page open in the local user's browser reaches the dashboard over
loopback; the browser then sends the attacker's host name, which is refused.

An IPv4 caller on a dual-stack listener (`::ffff:127.0.0.1`) counts as loopback. A host name other than the
loopback ones is refused even when it resolves to this machine, so an Aspire or container setup that forwards a
custom host name to the dashboard needs a real policy instead.

:::warning Reverse proxies
The check reads the connection's remote address. A reverse proxy on the same machine that does not forward
the client address (no `UseForwardedHeaders()`) makes every request look local, wherever it came from. Gate
such a deployment with a real policy, not `RequireLocalRequests()`.

When `UseForwardedHeaders()` replaces the remote address with a forwarded one, the request counts as local only
if the connection it arrived on was loopback too (read from the `X-Original-For` header the middleware records).
Still trust forwarded headers only from your own proxies: keep `KnownProxies` / `KnownNetworks` set rather than
clearing them.
:::

The same mechanism is available for any rule that signing in cannot satisfy — an API-key check, an allowlist — even in a host with no identity provider at all. Pin `WarpDashboardDefaults.DenyScheme` on the policy and its denials render as 403 instead of failing on a challenge that has no scheme to use:

```csharp
builder.Services.AddWarpDashboard();   // registers the deny scheme

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("WarpApiKey", policy => policy
        .AddAuthenticationSchemes(WarpDashboardDefaults.DenyScheme)
        .RequireAssertion(context => context.Resource is HttpContext http
            && http.Request.Headers["X-Api-Key"] == "…"));

app.MapWarpDashboard("/warp").RequireAuthorization("WarpApiKey");
```

## Host names on a dashboard without a gate

A dashboard with no authorization policy (the open default, or `AllowAnonymous()`) still checks the host name
on loopback connections: a request that arrives over loopback must name `localhost`, an address in
`127.0.0.0/8` or `[::1]` (any port), or it gets `403`. This covers the shell, the assets, the API and the hub.
Requests from other machines are not affected, and neither is a dashboard gated by a policy, the built-in login
or a fallback policy.

A setup that reaches a local dashboard under its own name (Aspire, a container port forwarded to `localhost`
with a custom host name, a reverse proxy on the same machine that keeps the public `Host`) lists that name in
ASP.NET Core's standard `AllowedHosts` setting, which the check honours:

```json
{
  "AllowedHosts": "warp.internal;*.apps.internal;localhost"
}
```

`"*"` (the template's default) lists no names, so only the loopback ones pass.

## Response headers

Every response the dashboard itself serves under the route prefix carries `X-Content-Type-Options: nosniff`
(unless your middleware already set it). A response that never reaches a dashboard endpoint, such as a 401 or
a redirect from your authorization, carries what your pipeline gives it. The SPA shell also carries
`X-Frame-Options: SAMEORIGIN`: a page of your own application's origin can show the dashboard in a frame, a
page of another site cannot. An `X-Frame-Options` your middleware sets is kept as it is, and a
`Content-Security-Policy` with `frame-ancestors` that you send takes precedence in the browser. The dashboard
sends no `Content-Security-Policy` of its own.

## Cross-site request forgery

Every state-changing dashboard API request (anything but `GET`, `HEAD`, `OPTIONS` and `TRACE`), login and
logout included, must carry the header `X-Warp-Request` (any value); without it the API answers
`400 Bad Request` and the endpoint never runs. A cross-site page can make the browser send a form post or a
simple `fetch` with the visitor's ambient credentials (your cookie, Windows authentication, or none at all
against a loopback-only dashboard), but it cannot add a custom header without a CORS preflight, which the
dashboard never grants.

The dashboard's own UI sends the header on every call, and so does the `api` client that the extension SDK
hands to dashboard extensions. A script or tool of your own that calls the dashboard API must add it:

```bash
curl -X POST -H "X-Warp-Request: 1" https://example.com/warp/api/jobs/failed/delete-by-type?type=...
```

The check covers endpoints that dashboard extensions map under the API group too.

The SignalR hub (realtime push) cannot take a custom header on its WebSocket, and a browser applies no CORS to
WebSockets, so the hub checks `Origin` instead: a negotiate or connect request whose `Origin` names another host,
or another port of the same host, gets `403`. Browsers always send `Origin` on these requests, so one without it
comes from a non-browser client and passes to authorization as before. Behind a reverse proxy, forward the original `Host`
(for example `UseForwardedHeaders` with `XForwardedHost`) so the dashboard sees its public host name.

## What is gated

Everything under the route prefix. Conventions apply to the SPA shell (`/warp`, `/warp/{**path}`), the SPA's static assets (`/warp/assets/...`), dashboard extension JS (`/warp/_ext/...`), every REST endpoint under `/warp/api/...`, and the SignalR hub — including its negotiate request and WebSocket upgrade.

The dashboard's own endpoints serve its embedded assets, rather than static-file middleware, because `StaticFileMiddleware` stands down once routing has matched an endpoint and the shell's catch-all route matches every asset path. Conditional requests still work — assets answer `If-None-Match` / `If-Modified-Since` with a 304.

The built-in login is the one deliberate exception: it gates the API and hub but leaves the shell and its
assets anonymous, because the shell renders the login form and needs its own JavaScript to do so. That includes
dashboard extension files: every embedded resource under an extension's `ResourceNamespace` with a known content
type is served under `/warp/_ext/{name}/`, so an extension author embeds only the files the browser needs there
(its built scripts and styles), never settings, source maps or other files under that namespace.

### Warp owns every path under the prefix

Because the shell's catch-all route claims `{prefix}/{**path}`, **content your own app serves under the
dashboard's prefix is no longer reachable** — in 3.x the dashboard was middleware and unmatched paths
continued down the pipeline. If you were serving, say, `wwwroot/warp/logo.png` and pointing `LogoUrl` at it,
move it outside the prefix. Host *endpoints* with literal routes still win over the catch-all; only
middleware-served content is affected.

### Route prefix

The prefix is normalized to a leading slash with no trailing slash, so `"warp"`, `"/warp"` and `"/warp/"`
are equivalent. Mounting at the application root (`"/"`) throws — the catch-all would swallow every request
in your app.

## Upgrading from 3.x

The right column uses today's names. `MapWarpUI` / `WarpUIOptions` / `namespace Warp.UI` were
renamed to `MapWarpDashboard` / `WarpDashboardOptions` / `namespace Warp.Dashboard` in 6.0 — see the
[6.0 release notes](/docs/releases).

| 3.x | Now |
|---|---|
| `app.UseWarpUI(...)` | `app.MapWarpDashboard(...)` — returns an endpoint builder |
| `options.Authorization = new MyFilter()` | an authorization policy + `.RequireAuthorization("...")` |
| `options.UnauthorizedRedirectUrl = "/login"` | your scheme's `LoginPath` (ASP.NET adds `returnUrl` and an access-denied path) |
| `options.UseBuiltInLogin<T>()` | `services.AddWarpDashboard().AddBuiltInLogin<T>()` + `.RequireWarpDashboardLogin()` |
| `new LocalRequestsOnlyAuthorizationFilter()` | `.RequireLocalRequests()` |
| `using Warp.UI.UIMiddleware;` | `using Warp.Dashboard;` |

### If you wrote your own `IWarpAuthorizationFilter`

Which replacement you want depends on **what your filter looked at**, because that decides whether "no" can mean *challenge*.

**It consulted the signed-in user** — a role, a claim, a permission keyed on `ctx.User`. This is the case the change was made for: your filter becomes a requirement plus a handler, and ASP.NET picks challenge or forbid for you.

```csharp
// 3.x — one bool for three different answers
public class WarpAuthFilter : IWarpAuthorizationFilter
{
    public bool Authorize(HttpContext ctx) =>
        ctx.User.Identity?.IsAuthenticated == true
        && ctx.RequestServices.GetRequiredService<IPermissionService>()
              .HasAsync(ctx.User, "warp.dashboard").GetAwaiter().GetResult();
}

options.Authorization = new WarpAuthFilter();
options.UnauthorizedRedirectUrl = "/login";
```

```csharp
// 4.0 — the authentication half is the framework's job, so drop it
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("WarpDashboard", policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new WarpDashboardRequirement()));

app.MapWarpDashboard("/warp").RequireAuthorization("WarpDashboard");
```

with the handler [shown above](#gating-on-your-own-policy) — the `.GetAwaiter().GetResult()` becomes an `await`. Delete your `IsAuthenticated` check: `RequireAuthenticatedUser()` is what makes an anonymous caller *challenge* to your `LoginPath` instead of dead-ending on a 401, and it is the whole point of the upgrade. Delete `UnauthorizedRedirectUrl` too — your scheme's `LoginPath` and `AccessDeniedPath` now cover both answers separately.

**It looked at anything else** — an API key header, an IP allowlist, a shared secret, a feature flag. Signing in cannot satisfy a rule like that, so the answer is always 403. A plain `RequireAuthorization` would try to *challenge* the anonymous caller instead, and in a host with no authentication scheme registered `ChallengeAsync` **throws**. Pin the deny scheme, [as shown under Localhost only](#localhost-only), and denials render as 403:

```csharp
builder.Services.AddWarpDashboard();   // registers the deny scheme

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("WarpDashboard", policy => policy
        .AddAuthenticationSchemes(WarpDashboardDefaults.DenyScheme)
        .RequireAssertion(context => context.Resource is HttpContext http && /* your check */));
```

`RequireAssertion` receives the `HttpContext` as `context.Resource`, which is how your filter's `HttpContext` parameter carries over. Fail closed when it is not an `HttpContext` — the pattern above does.

**If your filter did both** — an identity check *and* a non-challengeable one — keep the schemes off the policy and split the rules: identity requirements in the policy (so anonymous still challenges) and the extra rule as its own requirement returning failure.

Two smaller behaviour changes to know about:

- **`GET {prefix}/api/auth/status` only exists with the built-in login.** It is anonymous by necessity (it is
  the pre-login probe), so mapping it unconditionally would bypass whatever gate you applied and answer a
  constant `true` — wrong under a host policy, and a recon signal on a dashboard meant to be loopback-only.
- **Mapping two dashboards while the built-in login is registered now throws.** One cookie scheme has one
  cookie name and one path, so sign-in silently failed on all but the last one mapped.

`IWarpAuthorizationFilter` and `LocalRequestsOnlyAuthorizationFilter` are gone. A bool-returning filter could not distinguish "not signed in" from "not permitted", so both produced a bare 401, and `UnauthorizedRedirectUrl` — which redirected on every denial — bounced an authenticated-but-unpermitted user between the dashboard and the sign-in page forever. Being synchronous, it also forced a blocking `.GetAwaiter().GetResult()` on any permission check that read a database. Authorization policies fix all three.

`AddDataProtection()` is no longer needed for the dashboard — the cookie handler brings it.
