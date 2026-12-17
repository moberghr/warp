using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Warp.Core.BackgroundServices;

/// <summary>
/// <c>ILoggerProvider</c> that routes log calls from a specific service category into the
/// per-instance <see cref="IBackgroundServiceLogCollector"/>. Created once per running service
/// instance by the supervisor — not registered in DI.
/// </summary>
/// <remarks>
/// <c>CreateLogger(category)</c> returns a capturing <see cref="BackgroundServiceLogger"/>
/// only when the category exactly matches the service's logger category (its type's name as ILogger&lt;T&gt; spells it:
/// no generic arity or arguments). When one class backs
/// several registered services, each log call goes to the service running on that async flow.
/// All other categories receive <c>NullLogger.Instance</c> so unrelated framework logs are
/// not accidentally captured into the service's log table.
/// </remarks>
internal sealed class BackgroundServiceLoggerProvider : ILoggerProvider
{
    private readonly string _serviceCategoryName;
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public BackgroundServiceLoggerProvider(
        string serviceCategoryName,
        LogLevel minLogLevel,
        IBackgroundServiceLogCollector collector)
        : this(serviceCategoryName)
    {
        _routes[string.Empty] = new Route(minLogLevel, collector);
    }

    internal BackgroundServiceLoggerProvider(string serviceCategoryName)
    {
        _serviceCategoryName = serviceCategoryName;
    }

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName)
    {
        if (!string.Equals(categoryName, _serviceCategoryName, StringComparison.Ordinal))
        {
            return NullLogger.Instance;
        }

        return new BackgroundServiceLogger(this);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    // One category (the service class) can back several registered services; each gets its own collector,
    // keyed by service name.
    internal void AddService(string serviceName, LogLevel minLogLevel, IBackgroundServiceLogCollector collector)
    {
        lock (_gate)
        {
            _routes[serviceName] = new Route(minLogLevel, collector);
        }
    }

    // The collector for the log call on this flow: the one service of the category, or, when the class backs
    // several, the service the supervisor marked as running. A call outside any service's flow with several
    // candidates is dropped rather than written to the wrong service.
    internal Route? Resolve()
    {
        lock (_gate)
        {
            if (_routes.Count == 1)
            {
                return _routes.Values.First();
            }

            return BackgroundServiceLogContext.CurrentServiceName is { } name && _routes.TryGetValue(name, out var route)
                ? route
                : null;
        }
    }

    internal sealed record Route(LogLevel MinLogLevel, IBackgroundServiceLogCollector Collector);
}
