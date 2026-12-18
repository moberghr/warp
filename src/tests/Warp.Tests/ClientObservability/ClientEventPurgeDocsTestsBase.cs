using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// The statements of "Rows stored before you added a pattern" in <c>client-observability.md</c> (§8.27), run as the
/// page prints them: they must remove every stored client secret, the error inbox included, and nothing else.
/// </summary>
[GenerateDatabaseTests]
public abstract class ClientEventPurgeDocsTestsBase : IAsyncLifetime
{
    private const string Secret = "/success/SECRET";

    private readonly IDatabaseFixture _fixture;

    protected ClientEventPurgeDocsTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task DocumentedStatements_PendingClientErrors_LeaveNothingTheAggregatorCanBringBack()
    {
        var context = _fixture.CreateContext();
        context.Set<ClientEventLog>().Add(new ClientEventLog
        {
            Application = "shop",
            Type = ClientEventType.Error,
            Url = Secret,
            Timestamp = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow,
        });
        context.Set<ErrorOccurrence>().AddRange(Occurrence(ErrorSource.Client), Occurrence(ErrorSource.Job));
        await context.SaveChangesAsync(Ct);
        await AggregateAsync();

        // The same client error again, reported but not grouped yet when the statements run.
        context = _fixture.CreateContext();
        context.Set<ErrorOccurrence>().AddRange(Occurrence(ErrorSource.Client), Occurrence(ErrorSource.Job));
        await context.SaveChangesAsync(Ct);

        context = _fixture.CreateContext();
        await context.Database.ExecuteSqlRawAsync(DocumentedSql(TestDatabase.KindOf(context)), Ct);
        await AggregateAsync();

        context = _fixture.CreateContext();
        (await context.Set<ClientEventLog>().CountAsync(Ct)).ShouldBe(0);
        (await context.Set<ErrorOccurrence>().CountAsync(Ct)).ShouldBe(0);
        var issue = (await context.Set<ErrorGroup>().ToListAsync(Ct)).ShouldHaveSingleItem();
        issue.Source.ShouldBe(ErrorSource.Job);
        issue.Count.ShouldBe(2);
    }

    private static ErrorOccurrence Occurrence(ErrorSource source)
        => new()
        {
            Source = source,
            Kind = ErrorKind.Exception,
            ExceptionType = "TypeError",
            Message = $"cannot load {Secret}",
            Culprit = Secret,
            Timestamp = DateTime.UtcNow,
        };

    private static string DocumentedSql(TestDatabaseKind kind)
    {
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ClientObservability", "client-observability.md"));
        var heading = kind switch
        {
            TestDatabaseKind.PostgreSql => "-- PostgreSQL",
            TestDatabaseKind.SqlServer => "-- SQL Server",
            _ => "-- SQLite",
        };
        var start = page.IndexOf(heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0);

        // One block per database, each ended by an empty line or the end of the code block.
        var block = page[start..].ReplaceLineEndings("\n");

        return block.Split(["\n\n", "\n```"], 2, StringSplitOptions.None)[0];
    }

    private async Task AggregateAsync()
    {
        var context = _fixture.CreateContext();
        var aggregator = new ErrorGroupAggregator<TestContext>(
            new TestServerContext(context),
            Options.Create(new WarpServerConfiguration()),
            TimeProvider.System,
            TestNotifiers.EmptyDispatcher(),
            new ClientIssueAdmissions(),
            NullLogger<ErrorGroupAggregator<TestContext>>.Instance);

        await aggregator.ExecuteAsync(Ct);
    }
}
