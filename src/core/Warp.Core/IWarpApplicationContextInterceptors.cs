using System.ComponentModel;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Core;

/// <summary>
/// Interceptors a database provider adds to the application's own <c>DbContext</c> (the <c>TContext</c> of
/// <c>AddWarp&lt;TContext&gt;</c>), next to the ones Warp adds there itself. Warp's own contexts are configured through
/// <see cref="IWarpServerContextConfigurator"/> instead.
/// </summary>
/// <remarks>
/// <para>
/// A seam for Warp's provider packages, not for applications: an application adds its own interceptors in its
/// <c>AddDbContext</c> call. Hidden from IntelliSense for that reason.
/// </para>
/// <para>
/// A provider registers an implementation as a singleton with <c>TryAddEnumerable</c>; <c>AddWarp</c> reads every
/// registered one each time it builds <c>TContext</c>'s options and adds their interceptors once. With none registered,
/// <c>TContext</c>'s options are exactly what they are without this seam.
/// </para>
/// <para>
/// It is read while <c>TContext</c>'s options are being built, so an implementation must not depend on <c>TContext</c>,
/// on a scoped service, or on anything that reads the application's connection (a dependency of that kind deadlocked
/// startup once, #322): return interceptor instances that need nothing resolved. An interceptor added here runs for
/// every application context, whatever its provider, so it must leave alone a context it does not apply to.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IWarpApplicationContextInterceptors
{
    /// <summary>
    /// The interceptors to add to the application's context. Return the same instances on every call.
    /// </summary>
    IReadOnlyList<IInterceptor> Interceptors { get; }
}
