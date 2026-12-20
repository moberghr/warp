// Hand-curated list of Warp.Tests bases that run on SQLite for mutation testing (Stryker runs no database container).
// Add/remove entries here rather than creating separate files per test.
//
// SqliteFixture is Warp.Tests' own SQLite fixture, so a runner behaves as the base's generated _Sqlite class does:
// the worker claim, the message claim and every row lock run through SqliteWarpSqlQueries (TestTasks.QueriesFor),
// and a test the base skips on SQLite with SqliteSkip.When is skipped here too, with that reason.

using Warp.Tests.Admin;
using Warp.Tests.Core;
using Warp.Tests.Features.Cancellation;
using Warp.Tests.Features.Concurrency;
using Warp.Tests.Features.Retry;
using Warp.Tests.Messaging;
using Warp.Tests.Mutation.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.Orchestration;
using Warp.Tests.Reliability;
using Warp.Tests.Scheduling;
using Warp.Tests.Worker;

namespace Warp.Tests.Mutation;

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ActivityTraceTests_Sqlite(SqliteFixture fixture) : ActivityTraceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class BackgroundTaskTests_Sqlite(SqliteFixture fixture) : BackgroundTaskTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class BatchPublisherUnitTests_Sqlite(SqliteFixture fixture) : BatchPublisherUnitTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class CancellationModeTests_Sqlite(SqliteFixture fixture) : CancellationModeTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class CountBasedCleanupTests_Sqlite(SqliteFixture fixture) : CountBasedCleanupTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class CrashRecoveryTests_Sqlite(SqliteFixture fixture) : CrashRecoveryTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class DashboardBreakdownTests_Sqlite(SqliteFixture fixture) : DashboardBreakdownTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class ExpirationEdgeCaseTests_Sqlite(SqliteFixture fixture) : ExpirationEdgeCaseTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class FailedJobTypeFilterTests_Sqlite(SqliteFixture fixture) : FailedJobTypeFilterTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class HandlerLogTests_Sqlite(SqliteFixture fixture) : HandlerLogTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class HourlyStatsTests_Sqlite(SqliteFixture fixture) : HourlyStatsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobCommandServiceTests_Sqlite(SqliteFixture fixture) : JobCommandServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobExpirationTimeoutTests_Sqlite(SqliteFixture fixture) : JobExpirationTimeoutTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobGroupQueryServiceTests_Sqlite(SqliteFixture fixture) : JobGroupQueryServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobLogTests_Sqlite(SqliteFixture fixture) : JobLogTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class JobQueryServiceTests_Sqlite(SqliteFixture fixture) : JobQueryServiceTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class MessageRoutingErrorTests_Sqlite(SqliteFixture fixture) : MessageRoutingErrorTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class MessageRoutingTaskTests_Sqlite(SqliteFixture fixture) : MessageRoutingTaskTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class MetadataPublishPipelineTests_Sqlite(SqliteFixture fixture) : MetadataPublishPipelineTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class MutexTests_Sqlite(SqliteFixture fixture) : MutexTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class OrchestrationTaskTests_Sqlite(SqliteFixture fixture) : OrchestrationTaskTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PipelineTests_Sqlite(SqliteFixture fixture) : PipelineTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PriorityTests_Sqlite(SqliteFixture fixture) : PriorityTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PublisherOverloadTests_Sqlite(SqliteFixture fixture) : PublisherOverloadTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class PublisherTests_Sqlite(SqliteFixture fixture) : PublisherTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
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
public sealed class RecurringJobTests_Sqlite(SqliteFixture fixture) : RecurringJobTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RequeueEdgeCaseTests_Sqlite(SqliteFixture fixture) : RequeueEdgeCaseTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RetentionEdgeCaseTests_Sqlite(SqliteFixture fixture) : RetentionEdgeCaseTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RetentionTests_Sqlite(SqliteFixture fixture) : RetentionTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class RetryTests_Sqlite(SqliteFixture fixture) : RetryTestsBase(fixture);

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
public sealed class SpanPropagationTests_Sqlite(SqliteFixture fixture) : SpanPropagationTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class StatCounterTests_Sqlite(SqliteFixture fixture) : StatCounterTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class StatsTests_Sqlite(SqliteFixture fixture) : StatsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerDetailTests_Sqlite(SqliteFixture fixture) : WorkerDetailTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerIdLogTests_Sqlite(SqliteFixture fixture) : WorkerIdLogTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerJobLogsTests_Sqlite(SqliteFixture fixture) : WorkerJobLogsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class WorkerTests_Sqlite(SqliteFixture fixture) : WorkerTestsBase(fixture);
