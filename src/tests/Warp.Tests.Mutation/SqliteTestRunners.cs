// Hand-curated list of Warp.Tests bases that run against in-memory SQLite for mutation-testing speed.
// Add/remove entries here rather than creating separate files per test.
//
// The worker claim, the message claim and every row lock run on SQLite through SqliteWarpSqlQueries
// (Warp.Provider.Sqlite), which TestTasks.QueriesFor picks for a SQLite context, so no test here is
// skipped. A base whose test cannot run on SQLite (a provider-specific shape in the test itself, a
// nested transaction) keeps its runner and names that test in [SkipOnSqlite] with the reason.

using Warp.Tests.Admin;
using Warp.Tests.Core;
using Warp.Tests.Mutation.Fixtures;
using Warp.Tests.Observability;
using Warp.Tests.Orchestration;
using Warp.Tests.Scheduling;

namespace Warp.Tests.Mutation;

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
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
public sealed class FailedJobTypeFilterTests_Sqlite(SqliteFixture fixture) : FailedJobTypeFilterTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
public sealed class HourlyStatsTests_Sqlite(SqliteFixture fixture) : HourlyStatsTestsBase(fixture);

[Collection<SqliteCollection>]
[Trait("Category", "Sqlite")]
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
