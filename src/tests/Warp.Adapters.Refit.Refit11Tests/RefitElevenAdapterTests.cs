using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Refit;
using Shouldly;
using Warp.Adapters.Refit;
using Warp.Core;
using Warp.Core.Adapters;
using Warp.Core.Observability;

namespace Warp.Adapters.Refit.Refit11Tests;

/// <summary>
/// The Refit 11-16 branch of <c>Warp.Adapters.Refit</c>: registration binds to
/// <c>AddRefitClient&lt;T&gt;</c> and the operation name comes from the <c>RestMethodInfo</c> option (Refit 11
/// stamps no <c>Refit.MethodName</c>).
/// </summary>
[Trait("Category", "NoDb")]
public sealed class RefitElevenAdapterTests
{
    [TimedFact]
    public async Task AddAdapter_OnRefit11_RecordsOperationAsMethodName()
    {
        var adapterName = $"refit11-{Guid.NewGuid():N}";
        var operations = new List<string>();
        using var listener = StartOperationListener(adapterName, operations);
        await using var provider = BuildProvider(adapterName);
        var api = provider.GetRequiredService<IElevenApi>();

        await api.GetThing(1);
        await api.CreateThing();

        operations.ShouldBe([nameof(IElevenApi.GetThing), nameof(IElevenApi.CreateThing)]);
    }

    [TimedFact]
    public void AddAdapter_OnRefit11_RunsOnRefit11()
    {
        // Guards the point of this project: if the package graph ever lifts Refit here, the 11 branch is untested.
        typeof(RefitSettings).Assembly.GetName().Version!.Major.ShouldBe(11);
    }

    private static ServiceProvider BuildProvider(string adapterName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ElevenContext>();
        services.AddWarp<ElevenContext>(x =>
        {
            x.AddAdapters(y => y.Sink = RecordingSink.Otel);
            x.AddAdapter<IElevenApi>(adapterName, y =>
            {
                y.BaseUrl = new Uri("https://api.eleven.test");
                y.ConfigureHttpClientBuilder(z => z.ConfigurePrimaryHttpMessageHandler(() => new StubHandler()));
            });
        });

        return services.BuildServiceProvider();
    }

    private static MeterListener StartOperationListener(string adapterName, List<string> operations)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "warp.adapter.calls", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };

        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? adapter = null;
            string? operation = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "adapter", StringComparison.Ordinal))
                {
                    adapter = tag.Value as string;
                }

                if (string.Equals(tag.Key, "operation", StringComparison.Ordinal))
                {
                    operation = tag.Value as string;
                }
            }

            if (string.Equals(adapter, adapterName, StringComparison.Ordinal) && operation is not null)
            {
                lock (operations)
                {
                    operations.Add(operation);
                }
            }
        });

        listener.Start();

        return listener;
    }
}

/// <summary>A Refit interface for the Refit 11 tests; never calls a live endpoint.</summary>
public interface IElevenApi
{
    [Get("/things/{id}")]
    Task<string> GetThing(int id);

    [Post("/things")]
    Task<string> CreateThing();
}

/// <summary>The host context <c>AddWarp</c> requires; never opened (no database in this project).</summary>
public sealed class ElevenContext : DbContext;

/// <summary>Answers every request with a JSON string (no network).</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"ok\"") });
}
