using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Core.Handlers;
using Warp.Core.Services;
using Warp.Tests.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.TestData.Handlers;
using Warp.Worker;

namespace Warp.Tests.Worker;

// The start-up report of job types a server has unfinished jobs of and cannot run (#558): what counts, which queues,
// what is stored for the dashboard, and that a failed read gives up quietly. No job is changed by it.
[GenerateDatabaseTests]
public abstract class UnhandledJobTypeCheckTestsBase : IAsyncLifetime
{
    private const string GoneType = "Shop.Orders.SendInvoice, Shop.Orders, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string GoneHandler = "Shop.Orders.InvoiceHandler, Shop.Orders, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";

    private static readonly string[] DrainedQueues = [WarpQueues.Default];

    private readonly IDatabaseFixture _fixture;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly Guid _serverId = Guid.NewGuid();

    protected UnhandledJobTypeCheckTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync()
    {
        _logs.Dispose();

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task RunAsync_UnfinishedJobsOfARemovedType_ReportsTheTypeWithTheirCountAndStoresIt()
    {
        await InsertAsync(
            Job(GoneType, State.Enqueued),
            Job(GoneType, State.Scheduled),
            Job(GoneType, State.Awaiting),
            Job(GoneType, State.Processing),
            Job(typeof(CounterRequest).AssemblyQualifiedName!, State.Enqueued));

        var findings = await Check(x => x.AddTransient<IJobHandler<CounterRequest>, CounterCommand>())
            .RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 4));
        (await StoredAsync()).ShouldBe([(ServerGaugeKeys.UnhandledType(_serverId, UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice"), 4L)]);
        var warning = _logs.Logs.Where(x => x.Level == LogLevel.Warning).ShouldHaveSingleItem();
        warning.Message.ShouldContain("Shop.Orders.SendInvoice (4 jobs, type not found)");
    }

    [TimedFact]
    public async Task RunAsync_FinishedJobsOfARemovedType_AreNotReported()
    {
        await InsertAsync(Job(GoneType, State.Completed), Job(GoneType, State.Failed), Job(GoneType, State.Deleted));

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBeEmpty();
    }

    [TimedFact]
    public async Task RunAsync_RoutedJobWhoseHandlerClassWasRemoved_ReportsTheHandlerClass()
    {
        await InsertAsync(Job(typeof(BarrierMessage).AssemblyQualifiedName!, State.Enqueued, handlerType: GoneHandler));

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new UnhandledJobTypeFinding(UnhandledTypeProblem.HandlerNotFound, "Shop.Orders.InvoiceHandler", 1));
    }

    [TimedFact]
    public async Task RunAsync_JobAndUnroutedMessageWithoutAHandler_ReportsBothAndTheMessageOnAnyQueue()
    {
        var message = Job(typeof(BarrierMessage).AssemblyQualifiedName!, State.Enqueued, queue: "another-application");
        message.Kind = JobKind.Message;
        await InsertAsync(Job(typeof(CounterRequest).AssemblyQualifiedName!, State.Enqueued), message);

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBe(
        [
            new UnhandledJobTypeFinding(UnhandledTypeProblem.NoHandler, typeof(BarrierMessage).FullName!, 1, Kind: JobKind.Message),
            new UnhandledJobTypeFinding(UnhandledTypeProblem.NoHandler, typeof(CounterRequest).FullName!, 1),
        ]);
        (await StoredAsync()).Select(x => x.Key).ShouldBe(
            [
                ServerGaugeKeys.UnhandledType(_serverId, UnhandledTypeProblem.NoHandler, typeof(BarrierMessage).FullName!, JobKind.Message),
                ServerGaugeKeys.UnhandledType(_serverId, UnhandledTypeProblem.NoHandler, typeof(CounterRequest).FullName!),
            ],
            ignoreOrder: true);
    }

    // SQL Server's default collation makes the two spellings one key: one entry, counts summed, the first spelling
    // (ordinal order) kept, so the save keeps the report. PostgreSQL and SQLite keep them apart.
    [TimedFact]
    public async Task RunAsync_TwoRemovedTypesThatDifferOnlyInCase_StoresOneEntryWhereTheKeyIgnoresCase()
    {
        await InsertAsync(
            Job("Shop.Orders.sendInvoice, Shop.Orders", State.Enqueued),
            Job("Shop.Orders.SendInvoice, Shop.Orders", State.Enqueued),
            Job("Shop.Orders.SendInvoice, Shop.Orders", State.Scheduled),
            Job("Shop.Orders.CancelOrder, Shop.Orders", State.Enqueued));
        var ignoresCase = _fixture.CreateContext().Database.ProviderName!.Contains("SqlServer", StringComparison.Ordinal);

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        var cancel = new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.CancelOrder", 1);
        UnhandledJobTypeFinding[] expected = ignoresCase
            ? [cancel, new(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 3)]
            : [cancel, new(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 2), new(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.sendInvoice", 1)];
        findings.ShouldNotBeNull().ShouldBe(expected);
        (await StoredAsync()).Select(x => x.Value).ShouldBe(expected.Select(x => x.Jobs), ignoreOrder: true);
    }

    // The worker's claim compares the queue in SQL: on SQL Server's default collation a server draining "default" also
    // claims a job on "DEFAULT", so the check reports it there. PostgreSQL and SQLite compare exactly, and do not.
    [TimedFact]
    public async Task RunAsync_RemovedTypeOnAQueueThatDiffersOnlyInCase_IsReportedWhereTheClaimIgnoresCase()
    {
        await InsertAsync(Job(GoneType, State.Enqueued, queue: WarpQueues.Default.ToUpperInvariant()));
        var ignoresCase = _fixture.CreateContext().Database.ProviderName!.Contains("SqlServer", StringComparison.Ordinal);

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBe(
            ignoresCase ? [new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 1)] : []);
    }

    // Type.GetType throws for a name it cannot load (here a version it cannot parse) instead of returning null: that
    // job is reported as not found, and the other types are still reported.
    [TimedFact]
    public async Task RunAsync_TypeAndHandlerClassWhoseLoadThrows_AreReportedAsNotFoundBesideTheOthers()
    {
        await InsertAsync(
            Job("Shop.Orders.Broken, Shop.Orders, Version=x", State.Enqueued),
            Job(typeof(CounterRequest).AssemblyQualifiedName!, State.Enqueued, handlerType: "Shop.Orders.BrokenHandler, Shop.Orders, Version=x"),
            Job(GoneType, State.Enqueued));

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBe(
        [
            new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.Broken", 1),
            new UnhandledJobTypeFinding(UnhandledTypeProblem.HandlerNotFound, "Shop.Orders.BrokenHandler", 1),
            new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 1),
        ]);
    }

    [TimedFact]
    public async Task RunAsync_JobOfARemovedTypeOnAQueueTheServerDoesNotDrain_IsNotReported()
    {
        await InsertAsync(Job(GoneType, State.Enqueued, queue: "another-application"));

        var findings = await Check().RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBeEmpty();
    }

    [TimedFact]
    public async Task RunAsync_EveryTypeHandledAfterARestart_RemovesTheEarlierReportAndLogsNothing()
    {
        await using (var ctx = _fixture.CreateContext())
        {
            ctx.Set<Statistic>().Add(new Statistic { Key = ServerGaugeKeys.UnhandledType(_serverId, UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice"), Value = 4 });
            ctx.Set<Job>().Add(Job(typeof(CounterRequest).AssemblyQualifiedName!, State.Enqueued));
            await ctx.SaveChangesAsync(Ct);
        }

        var findings = await Check(x => x.AddTransient<IJobHandler<CounterRequest>, CounterCommand>())
            .RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBeEmpty();
        (await StoredAsync()).ShouldBeEmpty();
        _logs.Logs.ShouldNotContain(x => x.Level >= LogLevel.Warning);
    }

    [TimedFact]
    public async Task RunAsync_StateHoldsMoreJobsThanTheBound_ReportsAtLeastTheBound()
    {
        await InsertAsync(Job(GoneType, State.Enqueued), Job(GoneType, State.Enqueued), Job(GoneType, State.Enqueued), Job(GoneType, State.Scheduled));

        var findings = await Check(rowsPerState: 2).RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new UnhandledJobTypeFinding(UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice", 3, AtLeast: true));
        (await StoredAsync()).ShouldBe([(ServerGaugeKeys.UnhandledType(_serverId, UnhandledTypeProblem.TypeNotFound, "Shop.Orders.SendInvoice"), ServerGaugeKeys.UnhandledJobs(3, atLeast: true))]);
        _logs.Logs.Where(x => x.Level == LogLevel.Warning).ShouldHaveSingleItem().Message.ShouldContain("Shop.Orders.SendInvoice (at least 3 jobs, type not found)");
    }

    // The bound reads the oldest jobs of each state, where the jobs created before a deploy are; a newer one beyond it
    // is not seen.
    [TimedFact]
    public async Task RunAsync_RemovedTypeOnlyAmongTheNewestJobsBeyondTheBound_IsNotReported()
    {
        var older = Job(typeof(CounterRequest).AssemblyQualifiedName!, State.Enqueued);
        older.CreateTime = DateTime.UtcNow.AddHours(-1);
        await InsertAsync(older, Job(GoneType, State.Enqueued));

        var findings = await Check(x => x.AddTransient<IJobHandler<CounterRequest>, CounterCommand>(), rowsPerState: 1)
            .RunAsync(_fixture.CreateContext(), _serverId, DrainedQueues, Ct);

        findings.ShouldNotBeNull().ShouldBeEmpty();
    }

    [TimedFact]
    public async Task RunAsync_ReadFails_GivesUpWithOneDebugLineAndStoresNothing()
    {
        await InsertAsync(Job(GoneType, State.Enqueued));
        var context = _fixture.CreateContext();
        await context.DisposeAsync();

        var findings = await Check().RunAsync(context, _serverId, DrainedQueues, Ct);

        findings.ShouldBeNull();
        (await StoredAsync()).ShouldBeEmpty();
        _logs.Logs.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Debug);
    }

    private static Job Job(string type, State state, string? handlerType = null, string queue = WarpQueues.Default) =>
        new()
        {
            Id = Guid.NewGuid(),
            Kind = JobKind.Job,
            Type = type,
            HandlerType = handlerType,
            Message = "{}",
            Queue = queue,
            CurrentState = state,
            CreateTime = DateTime.UtcNow,
            ScheduleTime = DateTime.UtcNow,
        };

    private UnhandledJobTypeCheck Check(Action<IServiceCollection>? handlers = null, int rowsPerState = UnhandledJobTypeCheck.RowsPerState)
    {
        var services = new ServiceCollection();
        handlers?.Invoke(services);
        var isService = services.BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();
        var logger = new LoggerFactory([_logs]).CreateLogger<UnhandledJobTypeCheck>();

        return new UnhandledJobTypeCheck(isService, logger, rowsPerState);
    }

    private async Task InsertAsync(params Job[] jobs)
    {
        await using var ctx = _fixture.CreateContext();
        ctx.Set<Job>().AddRange(jobs);
        await ctx.SaveChangesAsync(Ct);
    }

    private async Task<List<(string Key, long Value)>> StoredAsync()
    {
        var prefix = ServerGaugeKeys.UnhandledTypes(_serverId);
        var rows = await _fixture.CreateContext().Set<Statistic>()
            .Where(x => x.Key.StartsWith(prefix))
            .Select(x => new { x.Key, x.Value })
            .ToListAsync(Ct);

        return [.. rows.Select(x => (x.Key, x.Value))];
    }
}
