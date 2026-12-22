using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Helper;
using Warp.Core.Retry;
using Warp.Core.Testing;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;
using Warp.Worker.Services;

namespace Warp.Tests.Testing;

// The job runner claims its job with a statement of its own (WarpJobRunner.ClaimAsync), not the provider's claim, so
// the two can drift: a column the real claim starts stamping, or a log row or counter it starts writing, would be
// missing from every runner test without an error. Each case runs one job through a real server's dispatcher and again
// through the runner, and compares field by field the row as its handler saw it (what the claim left), the row at
// rest, every log row and every counter. Values that legitimately differ between two runs (ids, instants) are reduced
// to their shape, as WorkerPathLockstepTests does.
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract partial class WarpJobRunnerLockstepTestsBase : IntegrationTestBase
{
    protected WarpJobRunnerLockstepTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    public enum Scenario
    {
        Completed = 1,
        Failed = 2,
        RetryScheduled = 3,
    }

    [TimedTheory]
    [InlineData(Scenario.Completed)]
    [InlineData(Scenario.Failed)]
    [InlineData(Scenario.RetryScheduled)]
    public async Task RunNextAsync_OneJob_LeavesEveryRowAsARealWorkerDoes(Scenario scenario)
    {
        var server = await RunAsync(scenario, throughRunner: false);
        var runner = await RunAsync(scenario, throughRunner: true);

        var differences = server.Keys
            .Union(runner.Keys, StringComparer.Ordinal)
            .Where(x => !string.Equals(server.GetValueOrDefault(x), runner.GetValueOrDefault(x), StringComparison.Ordinal))
            .Select(x => $"{x}: server = {server.GetValueOrDefault(x) ?? "(missing)"}, runner = {runner.GetValueOrDefault(x) ?? "(missing)"}")
            .ToList();

        differences.ShouldBeEmpty();

        // Two runs that agree because neither wrote anything would pass the comparison.
        server["claimed CurrentState"].ShouldBe(nameof(State.Processing));
        server["claimed CurrentWorkerId"].ShouldStartWith("(id ");
        server["claimed RunId"].ShouldStartWith("(id ");
        server.Keys.ShouldContain(x => x.StartsWith("log ", StringComparison.Ordinal));
        server.Keys.ShouldContain(x => x.StartsWith("counter stats:", StringComparison.Ordinal));
    }

    private async Task<Dictionary<string, string>> RunAsync(Scenario scenario, bool throughRunner)
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await Fixture.ResetAsync();
        var snapshots = new RowSnapshots();
        var parameters = scenario switch
        {
            Scenario.Completed => new JobParameters(),
            Scenario.Failed => new JobParameters().WithRetry(0),
            _ => new JobParameters().WithRetry(1, [3600]),
        };
        var expected = scenario switch
        {
            Scenario.Completed => State.Completed,
            Scenario.Failed => State.Failed,
            _ => State.Scheduled,
        };

        Guid jobId;

        // Stopped before anything is read: a server's graceful stop writes its counter buffer (the runner writes its
        // own at the end of the call).
        await using (var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: null,
            services =>
            {
                services.AddSingleton(snapshots);
                if (throughRunner)
                {
                    services.RemoveWarpHostedServices();
                }
                else
                {
                    // The aggregator folds the worker's error occurrences into issues and deletes them, on its own
                    // timer. It is a server task, which the runner does not run, so the server runs without it.
                    services.Remove(services.Single(x => x.ServiceType == typeof(IServerTask) && x.ImplementationType == typeof(ErrorGroupAggregator<TestContext>)));
                }
            }))
        {
            var publisher = server.CreatePublisher();
            jobId = await publisher.Enqueue(new RowSnapshotRequest { Fail = scenario != Scenario.Completed }, parameters);
            await publisher.SaveChangesAsync(ct);

            if (throughRunner)
            {
                (await server.JobRunner.RunNextAsync<RowSnapshotRequest>(ct)).State.ShouldBe(expected);
            }
            else
            {
                await server.WaitForJobState(jobId, expected);
            }
        }

        var future = DateTime.UtcNow.AddMinutes(30);
        await using var ctx = Fixture.CreateContext();
        var row = new Dictionary<string, string>(StringComparer.Ordinal);

        // Every id is named by where it first appears, so the comparison sees which values are the same id (the claim's
        // worker stamp and a log row's worker, say) without depending on the ids themselves.
        var ids = new Dictionary<Guid, string>();

        var claimed = snapshots.Claimed[jobId];
        foreach (var property in ctx.Entry(claimed).Properties)
        {
            row[$"claimed {property.Metadata.Name}"] = Shape(property.Metadata.Name, property.CurrentValue, future, ids);
        }

        var job = await ctx.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == jobId)
            .SingleAsync(ct);
        foreach (var property in ctx.Entry(job).Properties)
        {
            row[$"at rest {property.Metadata.Name}"] = Shape(property.Metadata.Name, property.CurrentValue, future, ids);
        }

        // Every column of every log row, keyed by event type and its rank among rows of that type.
        var logs = await ctx.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .ToListAsync(ct);
        foreach (var byType in logs.GroupBy(x => x.EventType, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var rank = 0;
            foreach (var log in byType.OrderBy(x => x.Timestamp))
            {
                foreach (var property in ctx.Entry(log).Properties)
                {
                    row[$"log {byType.Key}#{rank} {property.Metadata.Name}"] = Shape(property.Metadata.Name, property.CurrentValue, future, ids);
                }

                rank++;
            }
        }

        var occurrences = await ctx.Set<ErrorOccurrence>()
            .AsNoTracking()
            .ToListAsync(ct);
        row["error occurrences"] = occurrences.Count.ToString(CultureInfo.InvariantCulture);
        foreach (var occurrence in occurrences)
        {
            foreach (var property in ctx.Entry(occurrence).Properties)
            {
                row[$"error occurrence {property.Metadata.Name}"] = Shape(property.Metadata.Name, property.CurrentValue, future, ids);
            }
        }

        var counters = await ctx.Set<Counter>()
            .AsNoTracking()
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(ct);
        var totals = counters
            .Where(x => IsComparableCounter(x.Key))
            .GroupBy(x => BucketStamp().Replace(x.Key, "(bucket)"), StringComparer.Ordinal);
        foreach (var total in totals)
        {
            row[$"counter {total.Key}"] = total.Sum(x => x.Value).ToString(CultureInfo.InvariantCulture);
        }

        return row;
    }

    // Durations and latency histograms depend on how long a run took; the backlog sampler, error-group trend and
    // process gauges are written by server tasks on their own timers, which only the real server runs.
    private static bool IsComparableCounter(string key) =>
        !key.Contains(":pct:", StringComparison.Ordinal)
        && !key.Contains(":dur", StringComparison.Ordinal)
        && !key.Contains(":pcth:", StringComparison.Ordinal)
        && !key.StartsWith("errorgroup", StringComparison.Ordinal)
        && !key.StartsWith("qbacklog", StringComparison.Ordinal)
        && !key.StartsWith("warpsys", StringComparison.Ordinal);

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}(-\d{2}){0,2}", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BucketStamp();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnId();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T[0-9:.]+Z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnInstant();

    // How long the handler ran is the one number that differs between two runs of the same job.
    private static string Shape(string property, object? value, DateTime future, Dictionary<Guid, string> ids) => value switch
    {
        null => "null",
        Guid id => Role(id, ids),
        DateTime instant => instant > future ? "(future)" : "(past or now)",
        double when string.Equals(property, nameof(JobLog.DurationMs), StringComparison.Ordinal) => "(a duration)",
        string text => AnInstant().Replace(AnId().Replace(text, x => Role(Guid.Parse(x.Value), ids)), "(an instant)"),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static string Role(Guid id, Dictionary<Guid, string> ids)
    {
        if (!ids.TryGetValue(id, out var role))
        {
            role = string.Create(CultureInfo.InvariantCulture, $"(id {ids.Count + 1})");
            ids[id] = role;
        }

        return role;
    }
}
