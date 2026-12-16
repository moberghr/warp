using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;
using Warp.Core.Models;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.TestData.Handlers;
using Warp.Worker.Services;

namespace Warp.Tests.ErrorGrouping;

/// <summary>
/// The Issue details page's "View affected jobs" link (#478), end to end on the server side: a job fails, the
/// worker records its occurrence with the culprit, the aggregator makes the issue, and the jobs-by-type lookup the
/// link makes with that culprit lists the failing job. The culprit is the job type without its assembly, while the
/// job row stores the assembly-qualified name, so this is the pair that has to keep agreeing. Both worker paths,
/// because each builds the culprit itself (§8.33 lockstep).
/// </summary>
[GenerateDatabaseTests]
public abstract class IssueAffectedJobsNavigationTestsBase : IntegrationTestBase
{
    protected IssueAffectedJobsNavigationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenAJobSourceIssue_WhenItsCulpritIsLookedUpByType_ThenTheFailingJobIsListed(bool useDispatcher)
    {
        // Arrange: a job that throws; the aggregator's own loop is pushed out so the explicit run below is the drain.
        await using var server = await WarpTestServer.StartAsync(Fixture, config =>
        {
            config.UseDispatcher = useDispatcher;
            config.WorkerCount = 2;
            config.ErrorGroupingInterval = TimeSpan.FromMinutes(5);
        });
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new ThrowExceptionRequest());
        await publisher.SaveChangesAsync(Ct);

        // The occurrence rows commit with the terminal state, so they are there once the job reads Failed.
        await server.WaitForJobState(jobId, State.Failed, TimeSpan.FromSeconds(15));
        await server.RunServerTaskOnceAsync<ErrorGroupAggregator<TestContext>>(Ct);

        var fingerprint = await Fixture.CreateContext().Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Job)
            .Select(x => x.Fingerprint)
            .SingleAsync(Ct);
        var issue = await new ErrorGroupQueryService<TestContext>(Fixture.CreateContext(), TimeProvider.System, new WarpConfiguration()).GetGroup(fingerprint, Ct);
        issue.ShouldNotBeNull();
        issue.Culprit.ShouldBe(typeof(ThrowExceptionRequest).FullName);

        // Act: what `GET jobs/by-type?type={culprit}` runs for the link.
        var jobs = await new JobQueryService<TestContext>(Fixture.CreateContext(), TimeProvider.System)
            .GetJobsByType(new BaseListRequest { Page = 0, PageSize = 50 }, issue.Culprit, null);

        // Assert
        jobs.TotalCount.ShouldBe(1);
        var listed = jobs.Items.ShouldHaveSingleItem();
        listed.Id.ShouldBe(jobId);
        listed.CurrentState.ShouldBe(State.Failed);
        listed.Type.ShouldBe(typeof(ThrowExceptionRequest).AssemblyQualifiedName);
    }
}
