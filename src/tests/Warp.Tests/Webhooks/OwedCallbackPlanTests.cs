using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Worker.Services;

namespace Warp.Tests.Webhooks;

// StaleJobRecovery looks for owed exhausted callbacks on every pass, and Exhausted rows are kept for the whole retention.
// Filtered on the flag alone the query read every one of them (no index holds it); it must read none.
[GenerateDatabaseTests(SkipSqlite = "pins PostgreSQL and SQL Server query plans; SQLite's planner has no such guard")]
public abstract class OwedCallbackPlanTestsBase : IAsyncLifetime
{
    private const int RetainedRows = 3_000;

    // The table is several hundred pages; the seek reads a handful.
    private const int MaxPages = 50;

    private readonly IDatabaseFixture _fixture;

    protected OwedCallbackPlanTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task OwedCallbacks_ThousandsOfRetainedExhaustedRows_ReadsAHandfulOfPages(int owed)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        await using (var seed = _fixture.CreateContext())
        {
            seed.Set<WebhookDelivery>().AddRange(Enumerable.Range(0, RetainedRows).Select(x =>
                new WebhookDelivery
                {
                    Id = Guid.NewGuid(),
                    EventType = "order.created",
                    EventId = Guid.NewGuid().ToString(),
                    Url = "https://example.test/hook",
                    PayloadJson = new string('x', 1_000),
                    SigningMode = WebhookSigning.None,
                    RetrySchedule = [],
                    Status = WebhookDeliveryStatus.Exhausted,
                    AttemptCount = 1,
                    NextAttemptAt = x < owed ? now.AddMinutes(-1) : null,
                    ExhaustedCallbackPending = x < owed,
                    CreatedAt = now.AddSeconds(-x),
                }));
            await seed.SaveChangesAsync(ct);
        }

        await using var context = _fixture.CreateContext();
        var query = StaleJobRecovery<TestContext>.NextBatch(StaleJobRecovery<TestContext>.OwedCallbacks(context, now));

        (await query.CountAsync(ct)).ShouldBe(owed);
        var (pages, detail) = await QueryPages.MeasureAsync(context, query, ct);
        pages.ShouldBeLessThan(MaxPages, detail);
    }
}
