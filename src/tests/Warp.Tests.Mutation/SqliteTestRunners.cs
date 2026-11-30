// Hand-curated list of Warp.Tests bases that run against in-memory SQLite for mutation-testing speed.
// Add/remove entries here rather than creating separate files per test.
//
// Since 3.0 the worker claim, message claim and every row lock (requeue, delete, stale-job recovery,
// server cleanup) are provider SQL (IWarpSqlQueries, PostgreSQL / SQL Server only). SQLite cannot run
// them, and production code is never changed for SQLite, so:
//  - a base whose tests mostly reach that SQL is not listed; STRYKER.md ("Dropped runners") names them.
//  - a base with a few such tests is listed with [SkipOnSqlite] naming them.

using Warp.Tests.Admin;
using Warp.Tests.Core;
using Warp.Tests.Mutation.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.Orchestration;
using Warp.Tests.Scheduling;

namespace Warp.Tests.Mutation;

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "Server cleanup and stale-job recovery lock rows with provider SQL",
    nameof(BackgroundTaskTestsBase.ServerCleanup_DeadServer_RemovesWorkerGroupsAndWorkers),
    nameof(BackgroundTaskTestsBase.ServerCleanup_RemovesDeadServers),
    nameof(BackgroundTaskTestsBase.StaleJobRecovery_KeepsFreshJobs),
    nameof(BackgroundTaskTestsBase.StaleJobRecovery_RequeuesStaleJobs))]
public sealed class BackgroundTaskTests_Sqlite(SqliteFixture fixture) : BackgroundTaskTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class BatchPublisherUnitTests_Sqlite(SqliteFixture fixture) : BatchPublisherUnitTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class CountBasedCleanupTests_Sqlite(SqliteFixture fixture) : CountBasedCleanupTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class DashboardBreakdownTests_Sqlite(SqliteFixture fixture) : DashboardBreakdownTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ExpirationEdgeCaseTests_Sqlite(SqliteFixture fixture) : ExpirationEdgeCaseTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "Requeue locks job rows with provider SQL",
    nameof(FailedJobTypeFilterTestsBase.RequeueFailedJobsByType_MoreThanOneRound_RequeuesOldestRoundFirst),
    nameof(FailedJobTypeFilterTestsBase.RequeueFailedJobsByType_RequeuesAllMatchingJobs))]
public sealed class FailedJobTypeFilterTests_Sqlite(SqliteFixture fixture) : FailedJobTypeFilterTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "The worker claim is provider SQL",
    nameof(HourlyStatsTestsBase.GetAndProcessJob_FailedJob_IncrementsFailedStatAndItsHourlyBucket),
    nameof(HourlyStatsTestsBase.GetAndProcessJob_MultipleJobs_SucceededStatAndItsHourlyBucketAccumulate))]
public sealed class HourlyStatsTests_Sqlite(SqliteFixture fixture) : HourlyStatsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "Requeue and delete lock job rows with provider SQL",
    nameof(JobCommandServiceTestsBase.BulkDeleteJobs_ConcurrentRequeue_NeverCorruptsState),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_BatchParent_FlipsParentToAwaiting),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_ConcurrentDelete_NeverCorruptsParentJobCount),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_DirectJob_ClearsHandlerTypeAndUpdatesCounters),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_DuplicateIds_CountedAsSucceeded),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_LargeBatch_RequeuesAll),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_MessageParent_KeepsHandlerTypeAndBumpsParentOnce),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_RequeuesMultiple),
    nameof(JobCommandServiceTestsBase.BulkRequeueJobs_TwoConcurrentBulks_DoNotDeadlockAndConvergeJobCount),
    nameof(JobCommandServiceTestsBase.DeleteJob_AlreadyDeleted_NoOp),
    nameof(JobCommandServiceTestsBase.DeleteJob_ChildOfAMessage_NamesTheParentForTheOrchestrator),
    nameof(JobCommandServiceTestsBase.DeleteJob_CreatesDeletedLog),
    nameof(JobCommandServiceTestsBase.DeleteJob_SetsExpireAt),
    nameof(JobCommandServiceTestsBase.DeleteJob_SetsStateToDeleted),
    nameof(JobCommandServiceTestsBase.RequeueJob_ClearsExpireAt),
    nameof(JobCommandServiceTestsBase.RequeueJob_DirectJob_ClearsHandlerType),
    nameof(JobCommandServiceTestsBase.RequeueJob_MessageSpawnedJob_KeepsHandlerType),
    nameof(JobCommandServiceTestsBase.RequeueJob_SetsStateToEnqueued),
    nameof(JobCommandServiceTestsBase.RequeueJob_WithBatchParent_ResetsParentToAwaiting),
    nameof(JobCommandServiceTestsBase.RequeueJob_WithMessageParent_ResetsParentToProcessing))]
public sealed class JobCommandServiceTests_Sqlite(SqliteFixture fixture) : JobCommandServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobGroupQueryServiceTests_Sqlite(SqliteFixture fixture) : JobGroupQueryServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobQueryServiceTests_Sqlite(SqliteFixture fixture) : JobQueryServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class MetadataPublishPipelineTests_Sqlite(SqliteFixture fixture) : MetadataPublishPipelineTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class OrchestrationTaskTests_Sqlite(SqliteFixture fixture) : OrchestrationTaskTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PublisherTests_Sqlite(SqliteFixture fixture) : PublisherTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PublisherOverloadTests_Sqlite(SqliteFixture fixture) : PublisherOverloadTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RecurringJobTests_Sqlite(SqliteFixture fixture) : RecurringJobTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "Requeue locks job rows with provider SQL",
    nameof(RecurringJobBugTestsBase.RequeueJob_SetsScheduleTimeToNow))]
public sealed class RecurringJobBugTests_Sqlite(SqliteFixture fixture) : RecurringJobBugTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RecurringJobEdgeCaseTests_Sqlite(SqliteFixture fixture) : RecurringJobEdgeCaseTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RecurringJobLogCascadeTests_Sqlite(SqliteFixture fixture) : RecurringJobLogCascadeTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RecurringJobLogCleanupTests_Sqlite(SqliteFixture fixture) : RecurringJobLogCleanupTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ServerCommandServiceTests_Sqlite(SqliteFixture fixture) : ServerCommandServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ServerMonitoringTests_Sqlite(SqliteFixture fixture) : ServerMonitoringTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ServerQueryTests_Sqlite(SqliteFixture fixture) : ServerQueryTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
[SkipOnSqlite(
    "Message routing claims messages with provider SQL",
    nameof(SpanPropagationTestsBase.MessageRouting_MessageWithNullParentSpanId_ChildJobsHaveNullParentSpanId),
    nameof(SpanPropagationTestsBase.MessageRouting_PropagatesParentSpanIdToChildJobs))]
public sealed class SpanPropagationTests_Sqlite(SqliteFixture fixture) : SpanPropagationTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class StatsTests_Sqlite(SqliteFixture fixture) : StatsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerDetailTests_Sqlite(SqliteFixture fixture) : WorkerDetailTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerJobLogsTests_Sqlite(SqliteFixture fixture) : WorkerJobLogsTestsBase(fixture);
