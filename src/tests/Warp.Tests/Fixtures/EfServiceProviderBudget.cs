using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Warp.Tests.Fixtures;

[assembly: AssemblyFixture(typeof(EfServiceProviderBudget))]

namespace Warp.Tests.Fixtures;

// The rot guard for EfServiceProviderCaching: at the end of a run, fails it if EF's process-wide cache of internal
// service providers holds more than Budget. A run's set of cached shapes does not depend on test order, so the count is
// the same on every run of the same tests and this fails every time, where EF's own cap fails whichever test comes after
// the twentieth. Over the budget: build a test-only shape through Uncached(), or reuse a shape a host already builds.
// Enforced on every run: one category, NoDb included, builds a subset of the shapes the whole suite in one process
// builds (dotnet test without a filter), so a budget the whole run keeps holds for each CI row too.
public sealed class EfServiceProviderBudget : IAsyncDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    // EF's cap is twenty; the whole suite in one process holds fourteen: the four fixture shapes, a host's TContext and
    // Warp's own context per provider, a PostgreSQL host without a naming convention, and one with no extensions at all.
    public const int Budget = 15;

    private readonly Lock _gate = new();
    private readonly Dictionary<IDbContextOptions, string> _firstTests = [];
    private readonly List<IDisposable> _subscriptions = [];

    public EfServiceProviderBudget()
    {
        _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
    }

    public ValueTask DisposeAsync()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        // EF's own count, the one its cap reads. ServiceProviderCache is EF-internal, so a change to it fails here, by name.
        var cache = typeof(DbContext).Assembly.GetType("Microsoft.EntityFrameworkCore.Internal.ServiceProviderCache")
            ?.GetProperty("Instance")
            ?.GetValue(null);
        if (cache?.GetType().GetField("_configurations", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(cache) is not IDictionary cached)
        {
            return ValueTask.FromException(new InvalidOperationException("EF's ServiceProviderCache._configurations is gone: update EfServiceProviderBudget to EF's new cache."));
        }

        lock (_gate)
        {
            if (cached.Count <= Budget)
            {
                return ValueTask.CompletedTask;
            }

            var shapes = cached.Keys
                .Cast<IDbContextOptions>()
                .Select(x => $"  {string.Join(" + ", x.Extensions.Select(y => y.GetType().Name).DefaultIfEmpty("no extensions"))}: {_firstTests.GetValueOrDefault(x, "no context seen")}")
                .Order(StringComparer.Ordinal);

            return ValueTask.FromException(new InvalidOperationException(
                $"The run cached {cached.Count} EF internal service providers, over the budget of {Budget} (EF fails "
                + "every provider it builds once it holds twenty). Build a test-only options shape through Uncached() "
                + "(Helpers/EfServiceProviderCaching.cs). Each shape, with the first test seen on it:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, shapes)));
        }
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener value)
    {
        if (!string.Equals(value.Name, DbLoggerCategory.Name, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            _subscriptions.Add(value.Subscribe(this, x => string.Equals(x, CoreEventId.ContextInitialized.Name, StringComparison.Ordinal)));
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Value is not ContextInitializedEventData data)
        {
            return;
        }

        var core = data.ContextOptions.FindExtension<CoreOptionsExtension>();
        if (core is null || !core.ServiceProviderCachingEnabled || core.InternalServiceProvider is not null)
        {
            return;
        }

        // Keyed as EF keys its cache: options equality, the application service provider left out.
        var key = core.ApplicationServiceProvider is null
            ? data.ContextOptions
            : data.ContextOptions.WithExtension(core.WithApplicationServiceProvider(null));
        var test = Xunit.TestContext.Current.Test;

        lock (_gate)
        {
            _firstTests.TryAdd(key, $"{data.Context.GetType().Name} in {test?.TestDisplayName ?? "(no test)"}");
        }
    }

    void IObserver<DiagnosticListener>.OnError(Exception error)
    {
    }

    void IObserver<DiagnosticListener>.OnCompleted()
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error)
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnCompleted()
    {
    }
}
