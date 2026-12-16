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

        var options = new WarpClientObservabilityOptions();
        configure?.Invoke(options);

        if (!builder.Services.Any(x => x.ServiceType == typeof(IClientObservabilityMarker)))
        {
            // An earlier AddWarp registered the defaults: this call decides the sink and the context.
            RemoveDefaultPipeline(builder.Services);
        }

        // Presence marker for the dashboard "client" flag, registered regardless of sink.
        builder.Services.TryAddSingleton<IClientObservabilityMarker, ClientObservabilityMarker>();
        AddPipeline(builder.Services, ResolveContextType(builder), options.Sink);

        if (configure is not null)
        {
            builder.Services.Configure(configure);
        }

        return builder;
    }

    /// <summary>The pipeline with its defaults, for a host that only maps the endpoint. The first context wins: the queue has one reader.</summary>
    internal static void AddDefaultPipeline(IServiceCollection services, Type contextType)
    {
        if (!services.Any(x => x.ServiceType == typeof(ClientFrontends)))
        {
            AddPipeline(services, contextType, RecordingSink.Database);
        }
    }

    private static void RemoveDefaultPipeline(IServiceCollection services)
    {
        services.RemoveAll<DbClientEventRecorder>();
        services.RemoveAll<IClientEventRecorder>();
        foreach (var descriptor in services.Where(x => IsPipelineService(x.ImplementationType)).ToList())
        {
            services.Remove(descriptor);
        }
    }

    private static bool IsPipelineService(Type? type)
        => type is { IsGenericType: true }
            && (type.GetGenericTypeDefinition() == typeof(ClientEventFlusher<>) || type.GetGenericTypeDefinition() == typeof(ClientIngestRejectionFlusher<>));

    private static void AddPipeline(IServiceCollection services, Type contextType, RecordingSink sink)
    {
        // The in-memory ingest rate limiter applies under every sink (it guards the public endpoint, not the
        // DB write). Reads the per-minute cap from options at resolve time.
        services.TryAddSingleton(x =>
        {
            var o = x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

            return new ClientIngestRateLimiter(o.RateLimitPerMinute, x.GetRequiredService<TimeProvider>());
        });

        services.TryAddSingleton(x => new ClientFrontends(x.GetRequiredService<IOptions<WarpClientObservabilityOptions>>()));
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
}
