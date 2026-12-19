using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.ErrorGrouping;

/// <summary>
/// Read side of error grouping / Issues (§8.29): <see cref="ErrorGroupQueryService{TContext}"/> lists the durable
/// <see cref="ErrorGroup"/> rows with per-field filters + paging, and builds a group's detail — including the
/// hourly trend folded from the durable <c>errorgroup:</c> Statistic keys (survives raw-row cleanup, §8.22) and
/// the computed <c>IsNew</c> / <c>IsRegressed</c> flags. Both providers.
/// </summary>
[GenerateDatabaseTests]
public abstract class ErrorGroupQueryTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected ErrorGroupQueryTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private ErrorGroupQueryService<TestContext> Service() => new(_fixture.CreateContext(), TimeProvider.System, new WarpConfiguration());

    [TimedFact]
    public async Task GetGroups_FiltersBySourceStatusAndApplication_WithTotal()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().AddRange(
            Group("fp-job-shop", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop"),
            Group("fp-job-admin", ErrorSource.Job, ErrorGroupStatus.Unresolved, "admin"),
            Group("fp-client-shop", ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop"),
            Group("fp-job-shop-resolved", ErrorSource.Job, ErrorGroupStatus.Resolved, "shop"));
        await ctx.SaveChangesAsync(Ct);

        (await Service().GetGroups(ErrorSource.Job, null, null, null, 0, 50, Ct)).Total.ShouldBe(3);
        (await Service().GetGroups(null, ErrorGroupStatus.Unresolved, null, null, 0, 50, Ct)).Total.ShouldBe(3);
        (await Service().GetGroups(null, null, "shop", null, 0, 50, Ct)).Total.ShouldBe(3);
        (await Service().GetGroups(ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop", null, 0, 50, Ct)).Total.ShouldBe(1);
    }

    [TimedFact]
    public async Task GetGroups_PageFarPastTheEnd_ReturnsAnEmptyPage()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(Group("fp-job-shop", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop"));
        await ctx.SaveChangesAsync(Ct);

        var page = await Service().GetGroups(null, null, null, null, int.MaxValue, 200, Ct);

        page.Total.ShouldBe(1);
        page.Items.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task GetGroups_ApplicationFilter_AlsoListsClientIssuesItsFrontendShares()
    {
        // "shared" was first seen by admin-web; shop-web has a stored error of it, as the frontend overview counts it.
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().AddRange(
            Group("fp-own", ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop-web"),
            Group("fp-shared", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group("fp-foreign", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group("fp-job", ErrorSource.Job, ErrorGroupStatus.Unresolved, "admin-web"));
        ctx.Set<ClientEventLog>().AddRange(
            ClientError("shop-web", "fp-shared"),
            ClientError("admin-web", "fp-foreign"),
            ClientError("shop-web", "fp-job"));
        await ctx.SaveChangesAsync(Ct);

        // Without a source filter: a job group is never matched by a frontend's error.
        var list = await Service().GetGroups(null, ErrorGroupStatus.Unresolved, "shop-web", null, 0, 50, Ct);

        list.Total.ShouldBe(2);
        list.Items.Select(x => x.Fingerprint).Order(StringComparer.Ordinal).ShouldBe(["fp-own", "fp-shared"]);
    }

    [TimedFact]
    public async Task GetGroups_ClientApplicationFilter_TotalIsTheOverviewsIssueCount()
    {
        // A shared issue whose error was stored before the fingerprint column counts in both.
        var before = ClientError("shop-web", fingerprint: null);
        before.Name = "TypeError";
        before.Url = "/cart";
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().AddRange(
            Group("fp-own", ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop-web"),
            Group("fp-shared", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group(ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart"), ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group("fp-foreign", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"));
        ctx.Set<ClientEventLog>().AddRange(before, ClientError("shop-web", "fp-shared"));
        await ctx.SaveChangesAsync(Ct);

        var list = await Service().GetGroups(ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop-web", null, 0, 50, Ct);

        var overview = (await new ClientApplicationQueryService(_fixture.CreateContext(), TimeProvider.System, Options.Create(new WarpConfiguration())).GetOverview("shop-web", Ct)).ShouldNotBeNull();
        list.Total.ShouldBe(3);
        overview.IssueCount.ShouldBe(3);
        list.Items.Select(x => x.Fingerprint).Order(StringComparer.Ordinal)
            .ShouldBe(overview.Issues.Select(x => x.Fingerprint).Order(StringComparer.Ordinal));
    }

    [TimedFact]
    public async Task GetGroups_ApplicationIsTheProcessesSpelling_ListsTheFrontendsIssuesToo()
    {
        // The selector sends the roster's "Shop-Api"; the browser events and their groups are stored as "shop-api".
        var before = ClientError("shop-api", fingerprint: null);
        before.Name = "TypeError";
        before.Url = "/cart";
        var recomputed = ErrorFingerprint.Compute(ErrorSource.Client, "TypeError", "/cart");
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().AddRange(
            Group("fp-job", ErrorSource.Job, ErrorGroupStatus.Unresolved, "Shop-Api"),
            Group("fp-own", ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop-api"),
            Group("fp-shared", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group(recomputed, ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"),
            Group("fp-foreign", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"));
        ctx.Set<ClientEventLog>().AddRange(before, ClientError("shop-api", "fp-shared"));
        await ctx.SaveChangesAsync(Ct);

        var client = await Service().GetGroups(ErrorSource.Client, null, "Shop-Api", null, 0, 50, Ct);
        client.Items.Select(x => x.Fingerprint).ShouldBe(["fp-own", "fp-shared", recomputed], ignoreOrder: true);

        var all = await Service().GetGroups(null, null, "Shop-Api", null, 0, 50, Ct);
        all.Items.Select(x => x.Fingerprint).ShouldBe(["fp-job", "fp-own", "fp-shared", recomputed], ignoreOrder: true);
    }

    [TimedFact]
    public async Task GetGroups_FrontendsEventsAreGone_StillListsItsIssuesForTheProcessesSpelling()
    {
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().AddRange(
            Group("fp-own", ErrorSource.Client, ErrorGroupStatus.Unresolved, "shop-api"),
            Group("fp-foreign", ErrorSource.Client, ErrorGroupStatus.Unresolved, "admin-web"));
        await ctx.SaveChangesAsync(Ct);

        var list = await Service().GetGroups(ErrorSource.Client, null, "Shop-Api", null, 0, 50, Ct);

        list.Items.ShouldHaveSingleItem().Fingerprint.ShouldBe("fp-own");
    }

    [TimedFact]
    public async Task GetGroups_FiltersByKind()
    {
        var ctx = _fixture.CreateContext();
        var exception = Group("fp-exc", ErrorSource.Endpoint, ErrorGroupStatus.Unresolved, "shop");
        exception.Kind = ErrorKind.Exception;
        var statusCode = Group("fp-422", ErrorSource.Endpoint, ErrorGroupStatus.Unresolved, "shop");
        statusCode.Kind = ErrorKind.StatusCode;
        statusCode.StatusCode = 422;
        ctx.Set<ErrorGroup>().AddRange(exception, statusCode);
        await ctx.SaveChangesAsync(Ct);

        var list = await Service().GetGroups(null, null, null, ErrorKind.StatusCode, 0, 50, Ct);

        list.Total.ShouldBe(1);
        list.Items.ShouldHaveSingleItem().Fingerprint.ShouldBe("fp-422");
    }

    [TimedFact]
    public async Task GetGroups_OrdersByLastSeenDescAndPages()
    {
        var basis = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var ctx = _fixture.CreateContext();
        for (var i = 0; i < 3; i++)
        {
            var g = Group($"fp-{i}", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
            g.LastSeenAt = basis.AddMinutes(i);   // fp-2 is newest
            ctx.Set<ErrorGroup>().Add(g);
        }

        await ctx.SaveChangesAsync(Ct);

        var page = await Service().GetGroups(null, null, null, null, 0, 2, Ct);

        page.Total.ShouldBe(3);
        page.Items.Count.ShouldBe(2);
        page.Items[0].Fingerprint.ShouldBe("fp-2");   // newest first
        page.Items[1].Fingerprint.ShouldBe("fp-1");
    }

    [TimedFact]
    public async Task GetGroup_ReturnsDetailWithTrendFromStatistics()
    {
        const string fingerprint = "fp-trend";
        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(Group(fingerprint, ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop"));

        // Durable hourly trend keys: errorgroup:{fp}:{yyyy-MM-dd-HH}. Three ascending buckets.
        var hour0 = new DateTime(2026, 7, 28, 8, 0, 0, DateTimeKind.Utc);
        ctx.Set<Statistic>().AddRange(
            Stat(fingerprint, hour0, 2),
            Stat(fingerprint, hour0.AddHours(1), 5),
            Stat(fingerprint, hour0.AddHours(2), 1));
        await ctx.SaveChangesAsync(Ct);

        var detail = await Service().GetGroup(fingerprint, Ct);

        detail.ShouldNotBeNull();
        detail!.Fingerprint.ShouldBe(fingerprint);
        detail.Trend.Count.ShouldBe(3);
        detail.Trend.Select(x => x.Count).ShouldBe([2, 5, 1]);   // ascending by hour
        detail.Trend[0].Hour.ShouldBe(hour0);
    }

    [TimedFact]
    public async Task GetGroup_UnknownFingerprint_ReturnsNull()
    {
        (await Service().GetGroup("nope", Ct)).ShouldBeNull();
    }

    [TimedFact]
    public async Task GetGroup_ReturnsVersionEnvironmentAndParsedRecentSamples()
    {
        const string fingerprint = "fp-samples";
        var group = Group(fingerprint, ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        group.FirstSeenVersion = "1.4.2";
        group.LastSeenVersion = "1.5.0";
        group.Environment = "prod";
        group.RecentSamples =
            """[{"traceId":"3f2504e0-4f89-41d3-9a0c-0305e82c3301","timestamp":"2026-07-28T10:00:00Z","message":"boom","version":"1.5.0"}]""";

        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(group);
        var firstSeen = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        ctx.Set<ErrorGroupRelease>().AddRange(
            new ErrorGroupRelease { ErrorGroupId = group.Id, Release = "1.4.2", FirstSeenAt = firstSeen },
            new ErrorGroupRelease { ErrorGroupId = group.Id, Application = "web", Release = "1.5.0", FirstSeenAt = firstSeen.AddDays(1) });
        await ctx.SaveChangesAsync(Ct);

        var detail = await Service().GetGroup(fingerprint, Ct);

        detail.ShouldNotBeNull();
        detail!.FirstSeenVersion.ShouldBe("1.4.2");
        detail.LastSeenVersion.ShouldBe("1.5.0");
        detail.Releases.Select(x => (x.Application, x.Release, x.FirstSeenAt)).ShouldBe([("web", "1.5.0", firstSeen.AddDays(1)), (null, "1.4.2", firstSeen)]);
        detail.Environment.ShouldBe("prod");

        var sample = detail.RecentSamples.ShouldHaveSingleItem();
        sample.Message.ShouldBe("boom");
        sample.Version.ShouldBe("1.5.0");
        sample.TraceId.ShouldBe(Guid.ParseExact("3f2504e04f8941d39a0c0305e82c3301", "N"));
    }

    // A sample stored before 10.1 (or re-written by an older aggregator) has no jobId; it still reads, with JobId null,
    // beside a newer one that carries it.
    [TimedFact]
    public async Task GetGroup_SamplesWithAndWithoutAJobId_ReadBoth()
    {
        const string fingerprint = "fp-jobid";
        var jobId = Guid.Parse("0b9f6c1e-1d2a-4e3b-9c4d-5e6f7a8b9c0d");
        var group = Group(fingerprint, ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        group.RecentSamples =
            """[{"traceId":null,"timestamp":"2026-07-28T10:05:00Z","message":"new","version":"1.5.0","jobId":"0b9f6c1e-1d2a-4e3b-9c4d-5e6f7a8b9c0d"},{"traceId":null,"timestamp":"2026-07-28T10:00:00Z","message":"old","version":"1.4.2"}]""";

        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(group);
        await ctx.SaveChangesAsync(Ct);

        var detail = await Service().GetGroup(fingerprint, Ct);

        detail.ShouldNotBeNull();
        detail!.RecentSamples.Select(x => (x.Message, x.JobId)).ShouldBe([("new", (Guid?)jobId), ("old", null)]);
    }

    [TimedFact]
    public async Task GetGroup_MalformedRecentSamples_ReturnsEmptyList_NoThrow()
    {
        const string fingerprint = "fp-badjson";
        var group = Group(fingerprint, ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        group.RecentSamples = "not json {[";

        var ctx = _fixture.CreateContext();
        ctx.Set<ErrorGroup>().Add(group);
        await ctx.SaveChangesAsync(Ct);

        var detail = await Service().GetGroup(fingerprint, Ct);

        detail.ShouldNotBeNull();
        detail!.RecentSamples.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task GetGroups_ComputesIsNew_WhenFirstSeenWithin24h()
    {
        var ctx = _fixture.CreateContext();
        var fresh = Group("fp-fresh", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        fresh.FirstSeenAt = DateTime.UtcNow;
        var old = Group("fp-old", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        old.FirstSeenAt = DateTime.UtcNow.AddDays(-2);
        ctx.Set<ErrorGroup>().AddRange(fresh, old);
        await ctx.SaveChangesAsync(Ct);

        var items = (await Service().GetGroups(null, null, null, null, 0, 50, Ct)).Items;

        items.Single(x => string.Equals(x.Fingerprint, "fp-fresh", StringComparison.Ordinal)).IsNew.ShouldBeTrue();
        items.Single(x => string.Equals(x.Fingerprint, "fp-old", StringComparison.Ordinal)).IsNew.ShouldBeFalse();
    }

    [TimedFact]
    public async Task GetGroups_ComputesIsRegressed_WhenUnresolvedWithStatusChanged()
    {
        var ctx = _fixture.CreateContext();
        var regressed = Group("fp-regressed", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        regressed.StatusChangedAt = DateTime.UtcNow;   // re-opened after a resolve
        var plain = Group("fp-plain", ErrorSource.Job, ErrorGroupStatus.Unresolved, "shop");
        plain.StatusChangedAt = null;                  // never resolved
        ctx.Set<ErrorGroup>().AddRange(regressed, plain);
        await ctx.SaveChangesAsync(Ct);

        var items = (await Service().GetGroups(null, null, null, null, 0, 50, Ct)).Items;

        items.Single(x => string.Equals(x.Fingerprint, "fp-regressed", StringComparison.Ordinal)).IsRegressed.ShouldBeTrue();
        items.Single(x => string.Equals(x.Fingerprint, "fp-plain", StringComparison.Ordinal)).IsRegressed.ShouldBeFalse();
    }

    private static ErrorGroup Group(string fingerprint, ErrorSource source, ErrorGroupStatus status, string application) => new()
    {
        Fingerprint = fingerprint,
        Source = source,
        Kind = ErrorKind.Exception,
        ExceptionType = "System.NullReferenceException",
        Title = "boom",
        Culprit = "Acme.Orders.ProcessOrderRequest",
        Application = application,
        FirstSeenAt = DateTime.UtcNow,
        LastSeenAt = DateTime.UtcNow,
        Count = 1,
        Status = status,
    };

    private static ClientEventLog ClientError(string application, string? fingerprint) => new()
    {
        Application = application,
        Type = ClientEventType.Error,
        Fingerprint = fingerprint,
        Timestamp = DateTime.UtcNow,
        ReceivedAt = DateTime.UtcNow,
    };

    private static Statistic Stat(string fingerprint, DateTime hourUtc, long value) => new()
    {
        Key = $"errorgroup:{fingerprint}:{hourUtc.ToUniversalTime().ToString("yyyy-MM-dd-HH", CultureInfo.InvariantCulture)}",
        Value = value,
    };
}
