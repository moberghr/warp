using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Warp.Dashboard;

// Conventions for a dashboard that no authorization policy gates: no host policy, no built-in login, no
// RequireLocalRequests() and no fallback policy. Such a dashboard still answers a loopback connection only when
// it is addressed by a loopback host name (or a name the host listed in AllowedHosts), and one warning names the
// ways to gate it unless the host marked it open with AllowAnonymous().
internal static class WarpDashboardOpenAccess
{
    /// <summary>
    /// Adds, to every dashboard endpoint, <c>X-Content-Type-Options: nosniff</c> and, where no policy gates the
    /// endpoint, the host-name check for loopback connections. Applied through Finally so it sees the host's
    /// conventions and wraps every request-delegate guard they or Warp added.
    /// </summary>
    public static void Apply(WarpDashboardEndpointConventionBuilder mapped, string routePrefix, WarpDashboardGate gate)
        => mapped.Finally(builder =>
        {
            var services = builder.ApplicationServices;
            var access = Classify(builder.Metadata, services);

            if (access == Access.Unset && gate.ClaimUngatedWarning())
            {
                WarnUngated(services, routePrefix);
            }

            var inner = builder.RequestDelegate;
            if (inner == null)
            {
                return;
            }

            if (access != Access.Gated)
            {
                var allowedHosts = ReadAllowedHosts(services);
                var endpoint = inner;
                inner = context =>
                {
                    if (IsAddressedByAnAllowedName(context, allowedHosts))
                    {
                        return endpoint(context);
                    }

                    context.Response.StatusCode = StatusCodes.Status403Forbidden;

                    return Task.CompletedTask;
                };
            }

            // Authorization skips an endpoint marked AllowAnonymous (the built-in login's own endpoints), so
            // RequireLocalRequests() is applied to those here: where the dashboard is local only, signing in is too.
            if (IsLocalOnly(builder.Metadata) && builder.Metadata.OfType<IAllowAnonymous>().Any())
            {
                var endpoint = inner;
                inner = context =>
                {
                    if (WarpLoopback.IsLoopbackConnection(context) && WarpLoopback.IsLoopbackHost(context.Request.Host))
                    {
                        return endpoint(context);
                    }

                    context.Response.StatusCode = StatusCodes.Status403Forbidden;

                    return Task.CompletedTask;
                };
            }

            var guarded = inner;
            builder.RequestDelegate = context =>
            {
                var headers = context.Response.Headers;
                if (!headers.ContainsKey(HeaderNames.XContentTypeOptions))
                {
                    headers.XContentTypeOptions = "nosniff";
                }

                return guarded(context);
            };
        });

    // Logged when routing first builds the dashboard's endpoints (the first request to the application), from the
    // convention that sees each endpoint's final metadata. Building them at ApplicationStarted just to log this would
    // build every dashboard route twice, since routing builds its own copy anyway.
    private static void WarnUngated(IServiceProvider services, string routePrefix)
    {
        if (services.GetService<IHostEnvironment>()?.IsDevelopment() == true)
        {
            return;
        }

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WarpDashboardOpenAccess));
        logger.LogWarning(
            "The Warp dashboard at {RoutePrefix} is mapped without authorization: anyone who can reach this application can view and change its jobs. "
            + "Gate it with .RequireAuthorization(\"YourPolicy\"), with services.AddWarpDashboard().AddBuiltInLogin<TValidator>(), or with .RequireLocalRequests(); "
            + "call .AllowAnonymous() to keep it open on purpose. See https://moberghr.github.io/warp/docs/operations/dashboard-auth",
            routePrefix);
    }

    private static bool IsLocalOnly(IList<object> metadata)
        => metadata
            .OfType<IAuthorizeData>()
            .Any(x => string.Equals(x.Policy, WarpDashboardDefaults.LocalRequestsPolicy, StringComparison.Ordinal));

    private static Access Classify(IList<object> metadata, IServiceProvider services)
    {
        // The built-in login gates the API on its own and leaves the shell, its assets and the auth endpoints
        // anonymous by design (see ApplyBuiltInLoginGate).
        if (services.GetService<IWarpDashboardLoginMarker>() != null)
        {
            return Access.Gated;
        }

        if (metadata.OfType<IAllowAnonymous>().Any())
        {
            return Access.OpenOnPurpose;
        }

        if (metadata.OfType<IAuthorizeData>().Any() || metadata.OfType<AuthorizationPolicy>().Any())
        {
            return Access.Gated;
        }

        var fallback = services.GetService<IOptions<AuthorizationOptions>>()?.Value.FallbackPolicy;

        return fallback != null ? Access.Gated : Access.Unset;
    }

    // A request that does not arrive over loopback is not checked: the name matters only for a browser on this
    // machine. Over loopback, the Host must be a loopback name or match the host's own AllowedHosts list.
    private static bool IsAddressedByAnAllowedName(HttpContext context, List<StringSegment> allowedHosts)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp == null || !IPAddress.IsLoopback(remoteIp))
        {
            return true;
        }

        var host = context.Request.Host;
        if (WarpLoopback.IsLoopbackHost(host))
        {
            return true;
        }

        return allowedHosts.Count > 0 && host.HasValue && HostString.MatchesAny(host.Host, allowedHosts);
    }

    // AllowedHosts (HostFilteringOptions) lists the names the application answers to. "*" or an empty list
    // means it did not list any, so nothing beyond the loopback names is accepted.
    private static List<StringSegment> ReadAllowedHosts(IServiceProvider services)
    {
        var configured = services.GetService<IOptions<HostFilteringOptions>>()?.Value.AllowedHosts ?? [];

        if (configured.Any(x => string.Equals(x?.Trim(), "*", StringComparison.Ordinal)))
        {
            return [];
        }

        var listed = configured
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => new StringSegment(x.Trim()));

        return [.. listed];
    }

    private enum Access
    {
        Gated = 1,
        OpenOnPurpose = 2,
        Unset = 3,
    }
}
