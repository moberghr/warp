using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Warp.Tests.Fixtures;
using Xunit.Sdk;

[assembly: AssemblyFixture(typeof(EfServiceProviderBudget))]

namespace Warp.Tests.Fixtures;

// The rot guard for EfServiceProviderCaching: at the end of a NoDb run, fails it if EF's process-wide cache of internal
// service providers holds more than Budget. The NoDb suite's set of cached shapes does not depend on test order, so the
// count is the same on every run and this fails every time, where EF's own cap fails whichever test comes after the
// twentieth. Over the budget: build a test-only shape through Uncached(), or reuse a shape a host already builds.
// Enforced only when every context came from a NoDb test: a database run builds other shapes and is not budgeted here.
public sealed class EfServiceProviderBudget : IAsyncDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    // EF's cap is twenty; the NoDb suite holds thirteen.
    public const int Budget = 15;

    private readonly Lock _gate = new();
    private readonly Dictionary<IDbContextOptions, string> _firstTests = [];
    private readonly List<IDisposable> _subscriptions = [];
    private bool _outsideNoDb;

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
            if (_outsideNoDb || cached.Count <= Budget)
            {
                return ValueTask.CompletedTask;
            }

            var shapes = cached.Keys
                .Cast<IDbContextOptions>()
                .Select(x => $"  {string.Join(" + ", x.Extensions.Select(y => y.GetType().Name).DefaultIfEmpty("no extensions"))}: {_firstTests.GetValueOrDefault(x, "no context seen")}")
                .Order(StringComparer.Ordinal);

            return ValueTask.FromException(new InvalidOperationException(
                $"The NoDb run cached {cached.Count} EF internal service providers, over the budget of {Budget} (EF fails "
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
            if (test is not null && !IsNoDb(test))
            {
                _outsideNoDb = true;
            }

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

    private static bool IsNoDb(ITest test)
        => test.Traits.TryGetValue("Category", out var categories) && categories.Contains("NoDb", StringComparer.Ordinal);
}
