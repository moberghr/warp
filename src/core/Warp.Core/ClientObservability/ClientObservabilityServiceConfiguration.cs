using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Warp.Core.Observability;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Options for client (browser) observability (§8.27), set inside the <c>AddWarp</c> lambda:
/// <c>opt.AddClientObservability(o =&gt; o.AllowOrigin("https://shop.example.com"))</c>. Optional: <c>AddWarp</c> registers
/// the pipeline with its defaults, and it stays idle until <c>MapWarpClientObservability()</c> maps the ingest endpoint.
/// </summary>
public static class ClientObservabilityServiceConfiguration
{
    public static IWarpBuilder AddClientObservability(
        this IWarpBuilder builder,
        Action<WarpClientObservabilityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Presence marker for the dashboard "client" flag, registered regardless of sink.
        builder.Services.TryAddSingleton<IClientObservabilityMarker, ClientObservabilityMarker>();
        Apply(builder.Services, ResolveContextType(builder), configure);

        if (configure is not null)
        {
            builder.Services.Configure(configure);
        }

        return builder;
    }

    /// <summary>The pipeline with its defaults, for a host that only maps the endpoint. The first context wins: the queue has one reader.</summary>
    internal static void AddDefaultPipeline(IServiceCollection services, Type contextType)
    {
        if (Registration.Find(services) is null)
        {
            Apply(services, contextType, configure: null);
        }
    }

    // Every call registers the pipeline again from all the calls so far, so the sink is the one the combined options end
    // with, as IOptions will see them. Only what Warp itself added is taken away: a recorder the host registered, before
    // AddWarp or after it, stays, and TryAdd leaves it in charge.
    private static void Apply(IServiceCollection services, Type contextType, Action<WarpClientObservabilityOptions>? configure)
    {
        var registration = Registration.Find(services);
        if (registration is null)
        {
            registration = new Registration();
            services.AddSingleton(registration);
        }

        if (configure is not null)
        {
            registration.Configures.Add(configure);
        }

        foreach (var descriptor in registration.Added)
        {
            services.Remove(descriptor);
        }

        var options = new WarpClientObservabilityOptions();
        foreach (var x in registration.Configures)
        {
            x(options);
        }

        var before = new HashSet<ServiceDescriptor>(services, ReferenceEqualityComparer.Instance);
        AddPipeline(services, contextType, options.Sink);
        registration.Added = [.. services.Where(x => !before.Contains(x))];
    }

    private static void AddPipeline(IServiceCollection services, Type contextType, RecordingSink sink)
    {
        // The in-memory ingest rate limiter applies under every sink (it guards the public endpoint, not the
        // DB write). Reads the per-minute cap from options at resolve time.
        services.TryAddSingleton(x =>
        {
            var o = x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

            return new ClientIngestRateLimiter(o.RateLimitPerMinute, x.GetRequiredService<TimeProvider>());
        });

        // The same window per application, counting events: a bound on the rows each frontend stores per minute.
        services.TryAddKeyedSingleton(ClientIngestRateLimiter.ApplicationBudgetKey, (x, _) =>
        {
            var o = x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

            return new ClientIngestRateLimiter(o.MaxEventsPerApplicationPerMinute, x.GetRequiredService<TimeProvider>());
        });

        services.TryAddSingleton(x => new ClientFrontends(
            x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>(),
            x.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(x => new ClientIngestRejections(x.GetRequiredService<TimeProvider>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IHostedService), typeof(ClientIngestRejectionFlusher<>).MakeGenericType(contextType)));

        // The recorder, its flusher and the cardinality guard (which holds the distinct-name sets) belong to the DB
        // pipeline only: Otel writes no rows and no counters.
        if (sink is not (RecordingSink.Database or RecordingSink.Both))
        {
            return;
        }

        services.TryAddSingleton(x =>
        {
            var o = x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

            return new ClientEventCardinality(o.MaxDistinctErrorNames, o.MaxDistinctEventNames, o.MaxDistinctLogNames);
        });

        services.TryAddSingleton(x => new DbClientEventRecorder(
            x.GetRequiredService<IOptions<WarpConfiguration>>().Value.CallLogBufferCapacity));
        services.TryAddSingleton<IClientEventRecorder>(x => x.GetRequiredService<DbClientEventRecorder>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IHostedService), typeof(ClientEventFlusher<>).MakeGenericType(contextType)));
    }

    private static Type ResolveContextType(IWarpBuilder builder)
    {
        var contextType = builder.GetType()
            .GetInterfaces()
            .Where(x => x.IsGenericType)
            .Where(x => x.GetGenericTypeDefinition() == typeof(IWarpBuilder<>))
            .Select(x => x.GetGenericArguments()[0])
            .FirstOrDefault();

        return contextType ?? throw new InvalidOperationException(
            "AddClientObservability() could not determine the DbContext type from the Warp builder. Call it "
            + "inside the AddWarp<TContext>() / AddWarpServer<TContext>() configuration lambda so the client "
            + "event flusher can resolve your context.");
    }

    // What the calls so far asked for and what Warp registered for them. Kept in the collection, never resolved.
    private sealed class Registration
    {
        public List<Action<WarpClientObservabilityOptions>> Configures { get; } = [];

        public List<ServiceDescriptor> Added { get; set; } = [];

        public static Registration? Find(IServiceCollection services)
            => services
                .Where(x => x.ServiceType == typeof(Registration))
                .Select(x => x.ImplementationInstance)
                .OfType<Registration>()
                .FirstOrDefault();
    }
}
