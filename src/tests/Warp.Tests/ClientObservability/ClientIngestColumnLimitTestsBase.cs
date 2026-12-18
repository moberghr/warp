using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// Every value the ingest endpoint takes from a request is cut to the length of the <see cref="ClientEventLog"/> column it
/// is stored in, read from the model (<see cref="ColumnFit"/>), and the record then persists on every provider. Each field
/// is sent longer than its column.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientIngestColumnLimitTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ClientIngestColumnLimitTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task Post_EveryFieldLongerThanItsColumn_RecordFitsTheModelAndPersists()
    {
        await using var host = await ClientIngestTestHost.StartAsync();
        var json = JsonSerializer.Serialize(new
        {
            session = new string('s', 5_000),
            release = new string('r', 5_000),
            events = new[]
            {
                new
                {
                    type = "error",
                    name = new string('n', 5_000),
                    level = new string('l', 5_000),
                    message = new string('m', 9_000),
                    url = "https://shop.test/" + new string('u', 5_000),
                },
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, ClientIngestTestHost.IngestPath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-warp-key", "pk_test");
        request.Headers.TryAddWithoutValidation("User-Agent", new string('a', 5_000)).ShouldBeTrue();

        using var response = await host.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var record = host.Records.ShouldHaveSingleItem();

        // The release is kept whole or not at all, and the client address is an IPAddress's text (none on a TestServer).
        await using var context = _fixture.CreateContext();
        record.ShouldFitColumns<ClientEventRecord, ClientEventLog>(context.Model, nameof(ClientEventRecord.Release), nameof(ClientEventRecord.RemoteIp));
        record.Message.ShouldNotBeNull().ShouldStartWith("mmm");

        await ClientEventFlusher<TestContext>.PersistBatchAsync(context, [record], new ClientEventCardinality(200, 200, 200), new WarpConfiguration(), TimeProvider.System, Ct);
        (await _fixture.CreateContext().Set<ClientEventLog>().AsNoTracking().CountAsync(Ct)).ShouldBe(1);
    }
}
