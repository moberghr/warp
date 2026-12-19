using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.Data.Queries;
using Warp.Core.Logging;
using Warp.Worker;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

/// <summary>
/// <see cref="WarpServerConfiguration.CollectWhenIdleAfter"/>: one collection per idle period after jobs ran, read
/// from the running-job monitors, never while a job runs and never with the setting off.
/// </summary>
[Trait("Category", "NoDb")]
public class IdleCollectionTests
{
    private const long Megabyte = 1024 * 1024;

    private static readonly TimeSpan After = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _time = new();
    private readonly CountingCollector _collector = new();
    private bool _running;

    [TimedFact]
    public void Check_IdleForTheSettingAfterAJobRan_CollectsOnce()
    {
        var collection = Create();
        RunAJob(collection);

        collection.Check();
        _time.Advance(After);
        var collected = collection.Check();

        collected.ShouldBe(CountingCollector.Result);
        _collector.Count.ShouldBe(1);
    }

    [TimedFact]
    public void Check_IdleShorterThanTheSetting_DoesNotCollect()
    {
        var collection = Create();
        RunAJob(collection);

        collection.Check();
        _time.Advance(After - TimeSpan.FromSeconds(1));
        collection.Check();

        _collector.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Check_StillIdleAfterCollecting_DoesNotCollectAgain()
    {
        var collection = Create();
        RunAJob(collection);
        collection.Check();
        _time.Advance(After);
        collection.Check();

        _time.Advance(After * 5);
        collection.Check();
        _time.Advance(After * 5);
        collection.Check();

        _collector.Count.ShouldBe(1);
    }

    [TimedFact]
    public void Check_AnotherJobRanAfterCollecting_CollectsAgainOnceIdle()
    {
        var collection = Create();
        RunAJob(collection);
        collection.Check();
        _time.Advance(After);
        collection.Check();

        RunAJob(collection);
        collection.Check();
        _time.Advance(After);
        collection.Check();

        _collector.Count.ShouldBe(2);
    }

    [TimedFact]
    public void Check_JobRunningLongerThanTheSetting_NeverCollects()
    {
        var collection = Create();
        _running = true;

        for (var i = 0; i < 5; i++)
        {
            collection.Check();
            _time.Advance(After);
        }

        collection.Check();

        _collector.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Check_JobStartsAgainBeforeTheIdlePeriodEnds_RestartsTheIdlePeriod()
    {
        var collection = Create();
        RunAJob(collection);
        collection.Check();
        _time.Advance(After / 2);

        RunAJob(collection);
        collection.Check();
        _time.Advance(After / 2);
        collection.Check();

        _collector.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Check_NoJobEverRan_NeverCollects()
    {
        var collection = Create();

        collection.Check();
        _time.Advance(After * 10);
        collection.Check();

        _collector.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Check_SettingOff_NeverCollects()
    {
        var collection = new IdleCollection(() => _running, _collector, _time, after: null);
        RunAJob(collection);

        collection.Check();
        _time.Advance(TimeSpan.FromDays(1));
        collection.Check();

        _collector.Count.ShouldBe(0);
    }

    [TimedFact]
    public void Describe_HeapSizes_ReadsAsMegabytesBeforeAndAfter()
    {
        var collection = new HeapCollection((580 * Megabyte) + 1000, 150 * Megabyte, 600 * Megabyte, (210 * Megabyte) - 1000);

        var message = collection.Describe();

        message.ShouldBe("Collected after an idle period: heap 580 MB -> 150 MB, committed 600 MB -> 210 MB");
    }

    [TimedFact]
    public async Task ExecuteAsync_RunThatCollected_ReturnsTheHeapSizes()
    {
        var collection = Create();
        RunAJob(collection);
        collection.Check();
        _time.Advance(After);
        var task = CreateTask(collection);

        var message = await task.ExecuteAsync(Xunit.TestContext.Current.CancellationToken);

        message.ShouldBe("Collected after an idle period: heap 580 MB -> 150 MB, committed 600 MB -> 210 MB");
    }

    [TimedFact]
    public async Task ExecuteAsync_CheckThatCollectedNothing_ReturnsNull()
    {
        var collection = Create();
        RunAJob(collection);
        var task = CreateTask(collection);

        var message = await task.ExecuteAsync(Xunit.TestContext.Current.CancellationToken);

        message.ShouldBeNull();
    }

    [TimedFact]
    public void DefaultInterval_SettingOff_IsNull()
    {
        var task = new IdleCollectionTask(
            Create(),
            Microsoft.Extensions.Options.Options.Create(new WarpServerConfiguration()));

        task.DefaultInterval.ShouldBeNull();
    }

    [TimedFact]
    public void DefaultInterval_SettingOn_IsHalfTheMonitorTick()
    {
        var configuration = new WarpServerConfiguration
        {
            CollectWhenIdleAfter = After,
            LogFlushInterval = TimeSpan.FromSeconds(2),
            CancellationCheckInterval = TimeSpan.FromSeconds(5),
        };

        var task = new IdleCollectionTask(Create(), Microsoft.Extensions.Options.Options.Create(configuration));

        task.DefaultInterval.ShouldBe(TimeSpan.FromSeconds(1));
    }

    [TimedFact]
    public async Task AnyWatching_AJobRegisteredWithAGroupsMonitor_IsTrue()
    {
        var registry = new RunningJobMonitorRegistry();
        var monitor = CreateMonitor();
        registry.Add(CreateMonitor());
        registry.Add(monitor);
        var jobId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();

        using (monitor.Register(
            new JobRunOwner(jobId, Guid.NewGuid(), null, null),
            new JobLogCollector { JobId = jobId },
            new JobProgressCollector { JobId = jobId },
            new DeferredJobLog(),
            cts,
            CancellationToken.None))
        {
            registry.AnyWatching.ShouldBeTrue();
        }

        await monitor.StopAsync();
    }

    [TimedFact]
    public void AnyWatching_NoJobRegistered_IsFalse()
    {
        var registry = new RunningJobMonitorRegistry();
        registry.Add(CreateMonitor());
        registry.Add(CreateMonitor());

        registry.AnyWatching.ShouldBeFalse();
    }

    // A monitor whose loop never ticks within a test: nothing it holds is written, so it needs no database.
    private static RunningJobMonitor CreateMonitor()
    {
        var scopes = new ServiceCollection()
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var configuration = new WarpServerConfiguration
        {
            LogFlushInterval = TimeSpan.FromHours(1),
            CancellationCheckInterval = TimeSpan.FromHours(1),
        };

        return new RunningJobMonitor(
            scopes,
            TimeProvider.System,
            configuration,
            (_, _, _, _) => Task.FromResult<IReadOnlyCollection<RunningJobCancellation>>([]),
            NullLogger.Instance);
    }

    private static IdleCollectionTask CreateTask(IdleCollection collection) =>
        new(collection, Microsoft.Extensions.Options.Options.Create(new WarpServerConfiguration { CollectWhenIdleAfter = After }));

    private IdleCollection Create() => new(() => _running, _collector, _time, After);

    // A job seen running by one check, then finished.
    private void RunAJob(IdleCollection collection)
    {
        _running = true;
        collection.Check();
        _running = false;
    }

    private sealed class CountingCollector : IHeapCollector
    {
        public static readonly HeapCollection Result = new(580 * Megabyte, 150 * Megabyte, 600 * Megabyte, 210 * Megabyte);

        public int Count { get; private set; }

        public HeapCollection Collect()
        {
            Count++;

            return Result;
        }
    }
}
