using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Tests.Fixtures;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// A secret in a URL path must not reach any column, counter key or meter tag once a pattern covers it (§8.27),
/// from the ingest endpoint down to the stored rows.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientEventUrlSecretTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    // The Warp meter is process-wide; this name tells this test's measurements from a parallel test's.
    private readonly string _application = "url-secret-" + Guid.NewGuid().ToString("N");

    protected ClientEventUrlSecretTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // What the 9.0 script sends for a page at /success/SECRET that calls an API, navigates and throws.
    [TimedFact]
    public async Task Ingest_BatchOfAnOlderScript_StoresNoSecret()
    {
        var rows = await IngestAsync("""
            {"key":"pk_test","session":"abc123","release":"1.0","events":[
              {"type":"request","name":"GET","value":12,"url":"/api/orders/public/SECRET","traceId":"0af7651916cd43dd8448eb211c80319c","props":{"status":200}},
              {"type":"error","name":"TypeError","url":"/success/SECRET",
               "message":"Uncaught TypeError: cannot read https://shop.example/api/orders/public/SECRET?x=SECRET",
               "stack":"TypeError: x\n    at pay (https://shop.example/success/SECRET:12:34)\n    at https://shop.example/app.js:1:2",
               "breadcrumbs":[
                 {"t":1,"type":"fetch","data":"GET /api/orders/public/SECRET?x=SECRET -> 200"},
                 {"t":2,"type":"navigation","data":"/success/SECRET?step=2#SECRET"},
                 {"t":3,"type":"click","data":"BUTTON#pay"}]},
              {"type":"vital","name":"LCP","value":1200,"url":"/success/SECRET"}]}
            """);

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Type == ClientEventType.Request).Url.ShouldBe("/api/orders/public/{key}/{**rest}");

        var error = rows.Single(x => x.Type == ClientEventType.Error);
        error.Url.ShouldBe("/success/{key}");
        error.Message.ShouldBe("Uncaught TypeError: cannot read https://shop.example/api/orders/public/{key}/{**rest}");
        error.Stack.ShouldBe("TypeError: x\n    at pay (https://shop.example/success/{key}:12:34)\n    at https://shop.example/app.js:1:2");
        error.Breadcrumbs.ShouldBe("""[{"t":1,"type":"fetch","data":"GET /api/orders/public/{key}/{**rest} -> 200"},{"t":2,"type":"navigation","data":"/success/{key}"},{"t":3,"type":"click","data":"BUTTON#pay"}]""");
    }

    [TimedFact]
    public async Task Ingest_HandMadeBatch_StoresNoSecretInAnyField()
    {
        // Every client-sent string, the names that become counter keys included.
        var rows = await IngestAsync("""
            {"session":"/success/SECRET","release":"/success/SECRET","events":[
              {"type":"request","name":"/success/SECRET","url":"https://shop.example/api/orders/public/SECRET/items/SECRET?x=SECRET"},
              {"type":"error","name":"/success/SECRET","url":"\/success\/SEC RET?x=SECRET","message":"'/success/SECRET','/success/SECRET'","stack":"%2Fsuccess%2FSECRET"},
              {"type":"event","name":"opened /success/SECRET","props":{"/success/SECRET":{"to":["/success/SECRET?x=SECRET"]}}},
              {"type":"log","level":"/success/SECRET","message":"{\"url\":\"\\/success\\/SECRET\"}"},
              {"type":"vital","name":"/success/SECRET","value":1}]}
            """);

        rows.Count.ShouldBe(5);
    }

    private async Task<List<ClientEventLog>> IngestAsync(string json)
    {
        var tags = new List<string>();
        using var listener = ListenToWarpMeters(tags);
        await using var host = await ClientIngestTestHost.StartAsync(
            x => x.RedactUrl("/success/{key}").RedactUrl("/api/orders/public/{key}/{**rest}"),
            _application);

        await host.PostAsync(json);
        await ClientEventFlusher<TestContext>.PersistBatchAsync(
            _fixture.CreateContext(), host.Records, new ClientEventCardinality(200, 200, 200), new WarpConfiguration(), TimeProvider.System, Ct);

        var context = _fixture.CreateContext();
        var rows = await context.Set<ClientEventLog>().ToListAsync(Ct);
        var counters = await context.Set<Counter>().Select(x => x.Key).ToListAsync(Ct);
        var occurrences = await context.Set<ErrorOccurrence>().ToListAsync(Ct);

        // Whole rows, so a column added later is covered too. "RET" also catches a secret cut at a space.
        rows.ShouldAllBe(x => !JsonSerializer.Serialize(x).Contains("RET", StringComparison.Ordinal));
        counters.ShouldNotBeEmpty();
        counters.ShouldAllBe(x => !x.Contains("RET", StringComparison.Ordinal));
        occurrences.ShouldHaveSingleItem();
        occurrences.ShouldAllBe(x => !JsonSerializer.Serialize(x).Contains("RET", StringComparison.Ordinal));
        tags.ShouldNotBeEmpty();
        tags.ShouldAllBe(x => !x.Contains("RET", StringComparison.Ordinal));

        return rows;
    }

    private MeterListener ListenToWarpMeters(List<string> tagValues)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "Warp", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };

        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => Collect(tags));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => Collect(tags));
        listener.Start();

        return listener;

        void Collect(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var values = new List<string>();
            var isOwn = false;
            foreach (var tag in tags)
            {
                values.Add($"{tag.Value}");
                isOwn |= string.Equals(tag.Key, WarpTelemetryAttributes.MeterApplication, StringComparison.Ordinal) && string.Equals(tag.Value as string, _application, StringComparison.Ordinal);
            }

            if (isOwn)
            {
                tagValues.AddRange(values);
            }
        }
    }
}
