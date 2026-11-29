using System.Runtime.CompilerServices;
using Refit;
using Warp.Adapters.Http;

namespace Warp.Adapters.Refit;

/// <summary>
/// Outermost <see cref="DelegatingHandler"/> for a Refit-registered adapter. Refit stamps the interface
/// method onto <see cref="HttpRequestMessage.Options"/> when it builds each request (the
/// <c>Refit.MethodName</c> string on Refit 17, <c>RestMethodInfo</c> on 11-16); this handler reads it and
/// names the operation after the interface method
/// (<c>GetOrders</c>, <c>CreatePayment</c>) by pushing an ambient <see cref="WarpAdapterCall.Operation"/>
/// scope around the send. Because it runs before <c>WarpAdapterHandler</c> resolves the name, the method
/// name wins over the URL heuristic (and is never subject to the operation cardinality guard), while an
/// explicit per-request <see cref="HttpRequestMessageExtensions.WithWarpOperation"/> still takes
/// precedence. Non-Refit requests (neither option present) pass through untouched.
/// <para>
/// This is the <b>only</b> Warp component that references Refit — the operation name is bridged to
/// <c>Warp.Adapters.Http</c> exclusively through its public ambient-scope API, so no Refit type leaks
/// across the package boundary.
/// </para>
/// </summary>
internal sealed class RefitOperationNameReader : DelegatingHandler
{
    // Refit 17 stamps the interface method name under this literal key on every request. It is read as a
    // plain string so this type never references a Refit 17 API (the package minimum stays at 11.0.1).
    private const string MethodNameOptionKey = "Refit.MethodName";

    private static readonly HttpRequestOptionsKey<string> MethodNameKey = new(MethodNameOptionKey);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var operation = ReadOperationName(request);
        if (operation is null)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        using (WarpAdapterCall.Operation(operation))
        {
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// Reads the Refit interface method name for the request, or <see langword="null"/> when the request was
    /// not built by Refit (or carries no method name).
    /// <para>
    /// Version-agnostic across Refit 11-17. Refit 17 no longer exposes <c>RestMethodInfo</c> from Refit.dll but stamps the
    /// method name as a string under <c>Refit.MethodName</c>, so that key is read first. Refit 11-16 only
    /// stamp <c>RestMethodInfo</c>; that fallback lives in a separate non-inlined method so the JIT only
    /// loads the <c>RestMethodInfo</c> type when the string key is absent — under Refit 17 the type no
    /// longer exists publicly, and touching it would throw a <see cref="TypeLoadException"/> on every call.
    /// </para>
    /// </summary>
    internal static string? ReadOperationName(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Options.TryGetValue(MethodNameKey, out var methodName))
        {
            return string.IsNullOrWhiteSpace(methodName) ? null : methodName;
        }

        return HasRestMethodInfoOption(request) ? ReadLegacyRestMethodInfoName(request) : null;
    }

    private static bool HasRestMethodInfoOption(HttpRequestMessage request)
        => ((IDictionary<string, object?>)request.Options).ContainsKey(HttpRequestMessageOptions.RestMethodInfo);

    // Refit 11-16 path. Never inlined, so the RestMethodInfo type is only resolved when this method is first
    // called, which a Refit 17 request (or a non-Refit one) never does.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ReadLegacyRestMethodInfoName(HttpRequestMessage request)
    {
        var key = new HttpRequestOptionsKey<RestMethodInfo>(HttpRequestMessageOptions.RestMethodInfo);
        if (request.Options.TryGetValue(key, out var info) && !string.IsNullOrWhiteSpace(info?.Name))
        {
            return info.Name;
        }

        return null;
    }
}
