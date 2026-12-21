using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Services;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Worker;

// The real host runs the job type check once the server has registered (#558), stores the report under the server's
// id, leaves the job as it was, and removes the report with the server's rows when it stops.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class UnhandledJobTypeStartupIntegrationTestsBase : IntegrationTestBase
{
    private const string GoneType = "Shop.Orders.SendInvoice, Shop.Orders, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";

    protected UnhandledJobTypeStartupIntegrationTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [TimedFact]
    public async Task GivenAWaitingJobOfARemovedType_WhenTheServerStartsAndStops_ThenItsReportIsStoredAndRemovedWithIt()
    {
        // Scheduled a day out, so no worker claims (and fails) it while the test runs.
        var jobId = Guid.NewGuid();
        await using (var ctx = Fixture.CreateContext())
        {
            ctx.Set<Job>().Add(new Job
            {
                Id = jobId,
                Kind = JobKind.Job,
                Type = GoneType,
                Message = "{}",
                CurrentState = State.Scheduled,
                CreateTime = DateTime.UtcNow,
                ScheduleTime = DateTime.UtcNow.AddDays(1),
            });
            await ctx.SaveChangesAsync(Ct);
        }

        var server = await WarpTestServer.StartAsync(Fixture);
        var serverId = server.ServerId;
        var key = ServerGaugeKeys.UnhandledType(serverId, UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice");
        try
        {
            await WarpTestServer.WaitUntil("the server's job type report", () => Fixture.CreateContext().Set<Statistic>().AnyAsync(x => x.Key == key, Ct), ct: Ct);

            (await Fixture.CreateContext().Set<Statistic>().Where(x => x.Key == key).Select(x => x.Value).SingleAsync(Ct)).ShouldBe(1);
            (await server.GetJob(jobId)).CurrentState.ShouldBe(State.Scheduled);
        }
        finally
        {
            await server.DisposeAsync();
        }

        var prefix = ServerGaugeKeys.UnhandledTypes(serverId);
        (await Fixture.CreateContext().Set<Statistic>().AnyAsync(x => x.Key.StartsWith(prefix), Ct)).ShouldBeFalse();
    }
}
