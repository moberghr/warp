using Microsoft.EntityFrameworkCore;
using Warp.Core.Bridging;
using Warp.Core.Data;
using Warp.Core.Data.Converters;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;

namespace Warp.Core;

// Warp's entity model declarations, applied through ApplyWarpModel (rule 5.12).
public static partial class ServiceConfiguration
{
    public static void AddOutboxStateEntity(this ModelBuilder modelBuilder, string? schema = "warp")
    {
        AddJobEntity(modelBuilder, schema);
        AddRecurringJobEntity(modelBuilder, schema);
        AddRecurringJobLogEntity(modelBuilder, schema);
        AddServerEntity(modelBuilder, schema);
        AddWorkerEntity(modelBuilder, schema);
        AddWorkerGroupEntity(modelBuilder, schema);
        AddJobLogEntity(modelBuilder, schema);
        AddStatisticEntity(modelBuilder, schema);
        AddCounterEntity(modelBuilder, schema);
        AddServerTaskEntity(modelBuilder, schema);
        AddClusterTaskEntity(modelBuilder, schema);
        AddServerLogEntity(modelBuilder, schema);
        AddBackgroundServiceDefinitionEntity(modelBuilder, schema);
        AddBackgroundServiceInstanceEntity(modelBuilder, schema);
        AddBackgroundServiceLeaseEntity(modelBuilder, schema);
        AddBackgroundServiceLogEntity(modelBuilder, schema);
        AddAdapterDefinitionEntity(modelBuilder, schema);
        AddAdapterCallLogEntity(modelBuilder, schema);
        AddWebhookDeliveryEntity(modelBuilder, schema);
        AddWebhookEndpointEntity(modelBuilder, schema);
        AddEndpointCallLogEntity(modelBuilder, schema);
        AddClientEventLogEntity(modelBuilder, schema);
        AddApplicationInstanceEntity(modelBuilder, schema);
        AddApplicationInstanceLogEntity(modelBuilder, schema);
        AddApplicationDeployEntity(modelBuilder, schema);
        AddErrorGroupEntity(modelBuilder, schema);
        AddErrorGroupReleaseEntity(modelBuilder, schema);
        AddErrorOccurrenceEntity(modelBuilder, schema);
        AddSloDefinitionEntity(modelBuilder, schema);
        AddSloEvaluationEntity(modelBuilder, schema);
        AddMetricPointEntity(modelBuilder, schema);
        AddMetricInstrumentEntity(modelBuilder, schema);
        AddMetricBoardEntity(modelBuilder, schema);
        AddMetricBoardTileEntity(modelBuilder, schema);
        AddMetricAnnotationEntity(modelBuilder, schema);
        AddReceivedMessageEntity(modelBuilder, schema);
        AddSentMessageEntity(modelBuilder, schema);
    }

    private static void AddJobEntity(ModelBuilder modelBuilder, string? schema)
    {
        var job = modelBuilder.Entity<Job>();

        job.Property(p => p.Id);
        job.HasKey(p => p.Id);

        // Every enum property in the Warp model pins its provider type to int, on purpose. A consuming
        // context is free to declare `configurationBuilder.Properties<Enum>().HaveConversion<string>()`
        // in ConfigureConventions, and TContext owns the schema — so without an explicit pin that
        // convention makes these columns text. Two things then break at once: the provider claim SQL
        // bakes integer literals in (`"current_state" = 1`), and WarpContext mirrors names only,
        // so it keeps mapping the column as int and emits integer literals against text. Nothing would
        // execute. Explicit fluent configuration outranks a convention, so pinning here is the fix.
        job.Property(p => p.Kind).HasConversion<int>();
        job.Property(p => p.Type);
        job.Property(p => p.Message);
        job.Property(p => p.CreateTime);
        job.Property(p => p.ScheduleTime);
        job.Property(p => p.CurrentState).HasConversion<int>();
        job.Property(p => p.Queue);
        job.Property(p => p.ParentJobId);
        job.Property(p => p.HandlerType);
        job.Property(p => p.ExpireAt);
        job.Property(p => p.LastKeepAlive);

        // A concurrency token on Warp's own context only (WarpContext, #347), not here: it applies to every EF
        // update of a job in the context that has it, and the application's own updates of a job are not Warp's
        // to fence. (The SQL Server bulk-requeue deadlock once blamed on it was the requeue's set-based update
        // running through a secondary index; locking the rows in id order fixed it, 22161eaf.)
        job.Property(p => p.RunId);
        job.Property(p => p.TraceId);
        job.Property(p => p.SpawnedByJobId);
        job.Property(p => p.JobCount);
        job.Property(p => p.ContinuationOptions).HasConversion<int>();

        job.HasMany(x => x.ChildJobs)
            .WithOne(x => x.ParentJob)
            .HasForeignKey(x => x.ParentJobId);

        // Worker fetch: Kind + State + Queue + ScheduleTime. This index and the next, the scheduled and
        // the expiry ones are made PARTIAL by WarpPartialIndexes once the model is built (rule 6.15), so
        // a state transition writes no entry into an index whose readers never look for the new state.
        job.HasIndex(p => new { p.Kind, p.CurrentState, p.Queue, p.ScheduleTime });

        // Child job queries + failed children check during completion. On SQL Server it also carries Kind (INCLUDE), so
        // the batch list and the child counts, which ask for a parent's children of one kind, read no job row: without it
        // SQL Server joined the parent index to the listing index to find each child's Kind. SQL Server only, by its own
        // annotation set by name (Core references no provider); PostgreSQL and SQLite ignore it. Not on PostgreSQL:
        // measured, its reads gained 3x at best, two got slower, and the index lost its deduplication (rule 6.15).
        // The included property list is WarpJobIndexes' definition, which RecreateWarpJobIndexesOnline reads directly.
        job.HasIndex(p => new { p.ParentJobId, p.CurrentState })
            .HasAnnotation(WarpJobIndexes.SqlServerIncludeAnnotation, WarpJobIndexes.ParentIndexIncluded);

        // Dashboard listing pages: filter by Kind (+ CurrentState) and page ORDER BY CreateTime DESC.
        // JobQueryService.Jobs() pins Kind = Job and every list adds a state filter, so this index
        // supplies both the filter and the ordering and the page stops after `take` rows. The finished lists
        // (Completed/Failed/Deleted) sort by finish time only up to JobQueryService.FinishedOrderLimit jobs; a
        // longer one is ordered by CreateTime (then Id) off this index (JobQueryService.ToFinishedPageAsync).
        //
        // DO NOT DROP IT to speed up the worker claim. It is tempting: profiling a job backlog shows
        // this index reading ~14,000 tuples per scan and accounting for ~98% of all buffer traffic,
        // and dropping it measurably improves the claim (155s -> 12s of claim execution, 119.7M ->
        // 4.8M blocks, over 100k jobs). That is real, and it is still the wrong fix — the traffic is
        // the claim borrowing this index, not this index doing its own job badly.
        //
        // The claim filters Kind = Job AND CurrentState = Enqueued AND Queue = ANY($1) and orders by
        // Queue, ScheduleTime. The planner estimates ONE row for that predicate and actually gets
        // thousands, so it believes a scan-plus-Sort is cheap. A Sort cannot stop early — it must
        // consume its whole input before emitting a row — so LIMIT buys nothing and the claim reads
        // the entire enqueued range to return one job. Deleting this index only removes the plan the
        // planner escapes to; the misestimate that sends it there remains, and the dashboard's list
        // pages lose their index.
        //
        // Measured and REFUTED as fixes for that misestimate, so they need not be retried: autovacuum
        // tuning, more frequent ANALYZE, extended statistics on (Kind, CurrentState, Queue), a partial
        // index matching the claim predicate (verified used, ~31.5k scans, and still no change to the
        // misestimate; the claim index IS partial now, rule 6.15, but for write cost, not for this), and
        // plan_cache_mode = force_custom_plan. Reproduce any of it with
        // `Warp.ServerBenchmarks -- load --tune=...`.
        job.HasIndex(p => new { p.Kind, p.CurrentState, p.CreateTime });

        // ScheduledJobActivation's UPDATE ... WHERE CurrentState = Scheduled AND ScheduleTime <= now.
        // It deliberately does NOT filter on Kind — Publisher parks a delayed ITimeoutMessage as
        // Kind=Message in Scheduled (the saga-timeout mechanism), so narrowing the predicate to
        // Kind=Job to reuse the (Kind, CurrentState, ...) index would strand every saga timeout
        // forever. Without a CurrentState-leading index the planner falls back to the
        // (Kind, CurrentState, CreateTime) index on CurrentState alone, then heap-fetches EVERY
        // scheduled row and discards the future-dated ones. Measured on 250k rows / 5,675 scheduled:
        // 31.8ms, 2,686 buffers, "Rows Removed by Filter: 2,841" per tick. With this index the
        // predicate is fully covered: 0.35ms, 4 buffers, zero rows discarded.
        //
        // The cost scales with the number of rows sitting in Scheduled, NOT with total table size.
        // Write cost is one more index entry per insert and per state transition (+17.8% on a bulk
        // insert, +8.9% on a bulk state flip, ~5us of DB time over a job's whole lifetime).
        //
        // There is no jobs/sec break-even: write cost scales with the job rate and read cost scales
        // with the Scheduled backlog, which is itself proportional to the job rate, so throughput
        // cancels. The deciding variable is how LONG work sits in Scheduled — and Warp's own
        // defaults (retry [15,60,300], webhook retries [1m,10m,1h,6h], saga timeouts, rate-limit
        // Wait reschedules) keep that backlog large. A deployment with none of those gains little.
        // See docs/perf-results.md (2026-08-07) for the EXPLAIN output. Also serves the dashboard's
        // "scheduled jobs" listing.
        job.HasIndex(p => new { p.CurrentState, p.ScheduleTime });

        job.HasIndex(p => p.ExpireAt);
        job.HasIndex(p => p.TraceId);

        job.Property(p => p.CancellationMode).HasConversion<int>();

        job.Property(p => p.Metadata);

        job.Property(p => p.Application).HasMaxLength(200);

        job.Metadata.SetSchema(schema);
    }

    private static void AddRecurringJobEntity(ModelBuilder modelBuilder, string? schema)
    {
        var recurringJob = modelBuilder.Entity<RecurringJob>();

        recurringJob.Property(p => p.Id);
        recurringJob.HasKey(p => p.Id);

        recurringJob.Property(p => p.Name);
        recurringJob.HasIndex(p => p.Name).IsUnique();

        recurringJob.Property(p => p.Cron);
        recurringJob.Property(p => p.Queue);
        recurringJob.Property(p => p.CreatedAt);
        recurringJob.Property(p => p.NextExecution);
        recurringJob.Property(p => p.LastExecution);

        recurringJob.Property(p => p.DisabledAt);

        recurringJob.Property(p => p.TimeZoneId).HasMaxLength(100);
        recurringJob.Property(p => p.EndAt);
        recurringJob.Property(p => p.MaxRuns);
        recurringJob.Property(p => p.RunCount);

        recurringJob.Property(p => p.Version).IsConcurrencyToken();

        recurringJob.Metadata.SetSchema(schema);
    }

    private static void AddRecurringJobLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<RecurringJobLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.RecurringJobId);
        log.Property(p => p.JobId);
        log.Property(p => p.Skipped);
        log.Property(p => p.FinalState).HasConversion<int>();
        log.Property(p => p.CreatedAt);

        log.HasIndex(p => p.RecurringJobId);

        log.HasIndex(p => p.JobId);
        log.HasOne(p => p.Job).WithMany().HasForeignKey(p => p.JobId).OnDelete(DeleteBehavior.SetNull);

        log.Metadata.SetSchema(schema);
    }

    private static void AddServerEntity(ModelBuilder modelBuilder, string? schema)
    {
        var server = modelBuilder.Entity<Server>();

        server.Property(p => p.Id);
        server.HasKey(p => p.Id);

        server.Property(p => p.StartedTime);

        server.Property(p => p.LastHeartbeatTime);

        server.Property(p => p.ServiceCount);

        server.Property(p => p.PausedAt);

        server.Property(p => p.CoordinationVersion);

        server.Property(p => p.Application).HasMaxLength(200);
        server.Property(p => p.Version).HasMaxLength(200);
        server.Property(p => p.Environment).HasMaxLength(200);

        server.Metadata.SetSchema(schema);
    }

    private static void AddWorkerEntity(ModelBuilder modelBuilder, string? schema)
    {
        var worker = modelBuilder.Entity<Worker>();

        worker.Property(p => p.Id);
        worker.HasKey(p => p.Id);

        worker.Property(p => p.ServerId);
        worker.Property(p => p.StartedTime);
        worker.Property(p => p.LastHeartbeatTime);
        worker.Property(p => p.WorkerGroupId);

        worker.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId);

        worker.HasOne(p => p.WorkerGroup)
            .WithMany()
            .HasForeignKey(p => p.WorkerGroupId);

        worker.Metadata.SetSchema(schema);
    }

    private static void AddWorkerGroupEntity(ModelBuilder modelBuilder, string? schema)
    {
        var wg = modelBuilder.Entity<WorkerGroup>();

        wg.Property(p => p.Id);
        wg.HasKey(p => p.Id);

        wg.Property(p => p.ServerId);
        wg.Property(p => p.WorkerCount);
        wg.Property(p => p.Queues);
        wg.Property(p => p.PollingIntervalMs);
        wg.Property(p => p.PausedAt);

        wg.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId);

        wg.Metadata.SetSchema(schema);
    }

    private static void AddJobLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var jobLog = modelBuilder.Entity<JobLog>();

        jobLog.Property(p => p.Id);
        jobLog.HasKey(p => p.Id);

        jobLog.Property(p => p.JobId);
        jobLog.Property(p => p.EventType);
        jobLog.Property(p => p.Timestamp);
        jobLog.Property(p => p.Level);
        jobLog.Property(p => p.Message);
        jobLog.Property(p => p.Exception);
        jobLog.Property(p => p.DurationMs);
        jobLog.Property(p => p.WorkerId);
        jobLog.Property(p => p.Name).HasMaxLength(100);
        jobLog.Property(p => p.Value);

        // Composite index serving two query shapes:
        //   1. WHERE job_id = X — the by-job log listing on the detail page. Leading-column
        //      scan on the composite covers this; no separate (job_id) index needed.
        //   2. WHERE job_id = X AND event_type IN ('Completed','Failed','Deleted') ORDER BY
        //      timestamp DESC — the correlated subquery in
        //      JobQueryService.OrderByFinishedTimeDescending. Without the trailing columns
        //      the planner would table-scan the per-job slice and filter+sort in memory,
        //      which scales poorly for jobs with many log rows (handler logs, progress
        //      reports, retries).
        jobLog.HasIndex(p => new { p.JobId, p.EventType, p.Timestamp });

        jobLog.Metadata.SetSchema(schema);

        // No (WorkerId, Timestamp) index for the worker log page: every job would write to it, for one dashboard
        // read. Measured on PostgreSQL, where the read stays under 100 ms up to about 4M job log rows; on SQLite it
        // took seconds at 3M rows, and SQL Server was not measured (rule 6.15, design note 6.15).
    }

    private static void AddStatisticEntity(ModelBuilder modelBuilder, string? schema)
    {
        var stat = modelBuilder.Entity<Statistic>();

        stat.Property(p => p.Key);
        stat.HasKey(p => p.Key);
        stat.Property(p => p.Value);

        // No seed data — Statistic rows are created by the counter aggregator on demand.
        stat.Metadata.SetSchema(schema);
    }

    private static void AddCounterEntity(ModelBuilder modelBuilder, string? schema)
    {
        var counter = modelBuilder.Entity<Counter>();

        counter.Property(p => p.Id);
        counter.HasKey(p => p.Id);
        counter.Property(p => p.Key);
        counter.Property(p => p.Value);

        counter.HasIndex(p => p.Key);

        counter.Metadata.SetSchema(schema);
    }

    private static void AddClusterTaskEntity(ModelBuilder modelBuilder, string? schema)
    {
        var task = modelBuilder.Entity<ClusterTask>();

        task.Property(p => p.Name).HasMaxLength(200);
        task.HasKey(p => p.Name);
        task.Property(p => p.IntervalSeconds);
        task.Property(p => p.NextRunAt);
        task.Property(p => p.LeaseUntil);
        task.Property(p => p.ClaimedBy);
        task.Property(p => p.ClaimedAt);
        task.Property(p => p.RunRequestedAt);
        task.Property(p => p.LastRunAt);
        task.Property(p => p.LastServerId);
        task.Property(p => p.LastStatus);
        task.Property(p => p.LastMessage);
        task.Property(p => p.LastDurationMs);

        task.Metadata.SetSchema(schema);
    }

    private static void AddServerTaskEntity(ModelBuilder modelBuilder, string? schema)
    {
        var serverTask = modelBuilder.Entity<ServerTask>();

        serverTask.Property(p => p.Id);
        serverTask.HasKey(p => p.Id);
        serverTask.Property(p => p.ServerId);
        serverTask.Property(p => p.TaskName);
        serverTask.Property(p => p.IntervalSeconds);
        serverTask.Property(p => p.LastStatus);
        serverTask.Property(p => p.LastMessage);
        serverTask.Property(p => p.LastRun);
        serverTask.Property(p => p.LastDurationMs);

        serverTask.HasOne<Server>()
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Cascade);

        serverTask.HasIndex(p => p.ServerId);

        serverTask.Metadata.SetSchema(schema);
    }

    private static void AddServerLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var serverLog = modelBuilder.Entity<ServerLog>();

        serverLog.Property(p => p.Id);
        serverLog.HasKey(p => p.Id);
        serverLog.Property(p => p.ServerId);
        serverLog.Property(p => p.ServerTaskId);
        serverLog.Property(p => p.TaskName).HasMaxLength(200);
        serverLog.Property(p => p.Status);
        serverLog.Property(p => p.Message);
        serverLog.Property(p => p.Timestamp);
        serverLog.Property(p => p.DurationMs);

        serverLog.HasOne<Server>()
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Cascade);

        serverLog.HasIndex(p => p.ServerId);
        serverLog.HasIndex(p => p.ServerTaskId);
        serverLog.HasIndex(p => p.Timestamp);

        serverLog.Metadata.SetSchema(schema);
    }

    public static void AddCircuitBreakerStateEntity(ModelBuilder modelBuilder, string? schema)
    {
        var state = modelBuilder.Entity<CircuitBreakerState>();

        state.Property(p => p.GroupKey).HasMaxLength(200).IsRequired();
        state.HasKey(p => p.GroupKey);

        state.Property(p => p.FailureCount);
        state.Property(p => p.OpenUntil);
        state.Property(p => p.LastFailureAt);
        state.Property(p => p.State).HasConversion<int>();

        state.HasIndex(p => p.OpenUntil);

        state.Metadata.SetSchema(schema);
    }

    public static void AddConcurrencyLimitEntity(ModelBuilder modelBuilder, string? schema)
    {
        var limit = modelBuilder.Entity<ConcurrencyLimit>();

        limit.Property(p => p.Name).HasMaxLength(200).IsRequired();
        limit.HasKey(p => p.Name);

        limit.Property(p => p.Limit);
        limit.Property(p => p.UpdatedAt);

        limit.Metadata.SetSchema(schema);
    }

    public static void AddRateLimitBucketEntity(ModelBuilder modelBuilder, string? schema)
    {
        var bucket = modelBuilder.Entity<RateLimitBucket>();

        bucket.Property(p => p.Name).HasMaxLength(200).IsRequired();
        bucket.HasKey(p => p.Name);

        bucket.Property(p => p.WindowStartUtc);
        bucket.Property(p => p.CurrentCount);
        bucket.Property(p => p.TimestampsJson);
        bucket.Property(p => p.UpdatedAt);
        bucket.Property(p => p.NextSlotUtc);

        // The stale-bucket sweep (8.1) deletes buckets by last update; without an index it scans the table.
        bucket.HasIndex(p => p.UpdatedAt);

        bucket.Metadata.SetSchema(schema);
    }

    public static void AddRateLimitOverrideEntity(ModelBuilder modelBuilder, string? schema)
    {
        var ovr = modelBuilder.Entity<RateLimitOverride>();

        ovr.Property(p => p.Name).HasMaxLength(200).IsRequired();
        ovr.HasKey(p => p.Name);

        ovr.Property(p => p.Count);
        ovr.Property(p => p.WindowSeconds);
        ovr.Property(p => p.UpdatedAt);

        ovr.Metadata.SetSchema(schema);
    }

    public static void AddSagaJobLinkEntity(ModelBuilder modelBuilder, string? schema)
    {
        var link = modelBuilder.Entity<SagaJobLink>();

        link.HasKey(p => new { p.SagaId, p.JobId });
        link.Property(p => p.CreatedAt);

        // Activity-log ordering: range scan on SagaId + sort by CreatedAt.
        link.HasIndex(p => new { p.SagaId, p.CreatedAt });

        // Belt-and-braces FK to SagaState. The proxy/command-service path already removes links
        // alongside the saga via the change tracker, but a DB-level cascade catches direct DB
        // intervention or any future code path that doesn't go through the staged-RemoveRange
        // pattern.
        link.HasOne<SagaState>()
            .WithMany()
            .HasForeignKey(p => p.SagaId)
            .OnDelete(DeleteBehavior.Cascade);

        link.Metadata.SetSchema(schema);
    }

    public static void AddSagaStateEntity(ModelBuilder modelBuilder, string? schema)
    {
        var sagaState = modelBuilder.Entity<SagaState>();

        sagaState.Property(p => p.Id);
        sagaState.HasKey(p => p.Id);

        sagaState.Property(p => p.Type).HasMaxLength(400).IsRequired();
        sagaState.Property(p => p.CorrelationKey).HasMaxLength(200).IsRequired();
        sagaState.Property(p => p.StateJson).IsRequired();
        sagaState.Property(p => p.CreatedAt);
        sagaState.Property(p => p.UpdatedAt);

        sagaState.Property(p => p.Version).IsConcurrencyToken();

        // One live saga per (Type, CorrelationKey). Completion deletes the row, so re-use of
        // the correlation key after completion is immediately legal — same pattern as Wolverine.
        sagaState.HasIndex(p => new { p.Type, p.CorrelationKey }).IsUnique();

        // SagaQueryService.GetStats filters WHERE CreatedAt >= todayStart for the StartedToday
        // counter. Delete-on-completion bounds the table to live sagas only, but a deployment
        // with many long-lived sagas still benefits from an index lookup over a full scan.
        sagaState.HasIndex(p => p.CreatedAt);

        sagaState.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var def = modelBuilder.Entity<BackgroundServiceDefinition>();

        def.Property(p => p.Name).HasMaxLength(256).IsRequired();
        def.HasKey(p => p.Name);

        def.Property(p => p.DeclaredScope).HasConversion<int>();
        def.Property(p => p.FirstSeenAt);
        def.Property(p => p.LastSeenAt);

        def.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceInstanceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var inst = modelBuilder.Entity<BackgroundServiceInstance>();

        inst.HasKey(p => new { p.ServerId, p.ServiceName });

        inst.Property(p => p.ServerId);
        inst.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        inst.Property(p => p.DeclaredScope).HasConversion<int>();
        inst.Property(p => p.Status).HasConversion<int>();
        inst.Property(p => p.StartedAt);
        inst.Property(p => p.LastHeartbeatAt);
        inst.Property(p => p.LastError).HasMaxLength(4096);
        inst.Property(p => p.LastErrorAt);
        inst.Property(p => p.RestartCount);

        // FK → Definition. Restrict: must delete instance before definition.
        inst.HasOne<BackgroundServiceDefinition>()
            .WithMany()
            .HasForeignKey(p => p.ServiceName)
            .OnDelete(DeleteBehavior.Restrict);

        // FK → Server (nav property). Restrict: ServerCleanup and StopAsync explicitly
        // delete the Instance rows before the Server row, so cascade would be redundant.
        inst.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // ServerCleanup scans by ServerId to remove stale-server rows.
        inst.HasIndex(p => p.ServerId);

        inst.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceLeaseEntity(ModelBuilder modelBuilder, string? schema)
    {
        var lease = modelBuilder.Entity<BackgroundServiceLease>();

        lease.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        lease.HasKey(p => p.ServiceName);

        lease.Property(p => p.HolderServerId);
        lease.Property(p => p.LeaseExpiresAt);

        // FK → Definition. Restrict: must delete lease before definition.
        lease.HasOne<BackgroundServiceDefinition>()
            .WithMany()
            .HasForeignKey(p => p.ServiceName)
            .OnDelete(DeleteBehavior.Restrict);

        // FK → Server via HolderServerId (nav: HolderServer). Restrict: same reasoning as Instance.
        lease.HasOne(p => p.HolderServer)
            .WithMany()
            .HasForeignKey(p => p.HolderServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // ServerCleanup scans by HolderServerId to release leases held by dead servers.
        lease.HasIndex(p => p.HolderServerId);

        lease.Metadata.SetSchema(schema);
    }

    public static void AddAdapterDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var def = modelBuilder.Entity<AdapterDefinition>();

        def.Property(p => p.Id);
        def.HasKey(p => p.Id);

        def.Property(p => p.Name).HasMaxLength(200).IsRequired();
        def.Property(p => p.FirstSeenAt);
        def.Property(p => p.LastSeenAt);
        def.Property(p => p.ConfigSummary).HasMaxLength(1024);
        def.Property(p => p.GroupLabel).HasMaxLength(64);
        def.Property(p => p.SharedPolicyJson);
        def.Property(p => p.SharedPolicyHash).HasMaxLength(128);
        def.Property(p => p.HasPolicyConflict);

        // Adapter name is the cluster-wide identity — one definition per name.
        def.HasIndex(p => p.Name).IsUnique();

        // ExpirationCleanup scans by LastSeenAt to remove orphaned definitions.
        def.HasIndex(p => p.LastSeenAt);

        def.Metadata.SetSchema(schema);
    }

    public static void AddAdapterCallLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<AdapterCallLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.AdapterName).HasMaxLength(200).IsRequired();
        log.Property(p => p.Operation).HasMaxLength(200).IsRequired();
        log.Property(p => p.GroupName).HasMaxLength(200);
        log.Property(p => p.Timestamp);
        log.Property(p => p.DurationMs);
        log.Property(p => p.Attempts);
        log.Property(p => p.Outcome).HasConversion<int>();
        log.Property(p => p.StatusCode);
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);
        log.Property(p => p.RequestSummary).HasMaxLength(2048);
        log.Property(p => p.RequestHeaders);
        log.Property(p => p.ResponseHeaders);
        log.Property(p => p.RequestBody);
        log.Property(p => p.ResponseBody);
        log.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        log.Property(p => p.TraceId).HasMaxLength(64);
        log.Property(p => p.TagsJson);
        log.Property(p => p.CorrelationId).HasMaxLength(200);
        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.ExpireAt);

        // Per-adapter recent-calls listing.
        log.HasIndex(p => new { p.AdapterName, p.Timestamp });

        // Per-group recent-calls listing / stats.
        log.HasIndex(p => new { p.AdapterName, p.GroupName, p.Timestamp });

        // Domain-record lookup by correlation id (e.g. webhook delivery attempts).
        log.HasIndex(p => new { p.AdapterName, p.CorrelationId });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddEndpointCallLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<EndpointCallLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.Method).HasMaxLength(16).IsRequired();
        log.Property(p => p.RouteTemplate).HasMaxLength(1024).IsRequired();
        log.Property(p => p.Operation).HasMaxLength(200).IsRequired();
        log.Property(p => p.GroupName).HasMaxLength(200);
        log.Property(p => p.Timestamp);
        log.Property(p => p.DurationMs);
        log.Property(p => p.Outcome).HasConversion<int>();
        log.Property(p => p.StatusCode);
        log.Property(p => p.RemoteIp).HasMaxLength(64);
        log.Property(p => p.Session).HasMaxLength(128);
        log.Property(p => p.UserAgent).HasMaxLength(1024);
        log.Property(p => p.User).HasMaxLength(256);
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);
        log.Property(p => p.RequestHeaders);
        log.Property(p => p.ResponseHeaders);
        log.Property(p => p.RequestBody);
        log.Property(p => p.ResponseBody);
        log.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        log.Property(p => p.TraceId);
        log.Property(p => p.TagsJson);
        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.ExpireAt);

        // Per-endpoint recent-calls listing (identity = method + route template).
        log.HasIndex(p => new { p.Method, p.RouteTemplate, p.Timestamp });

        // Request→jobs drill-down joins jobs on the shared trace id.
        log.HasIndex(p => p.TraceId);

        // Session-timeline query (all server calls a browser session made).
        log.HasIndex(p => new { p.Session, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddClientEventLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<ClientEventLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        log.Property(p => p.Application).HasMaxLength(200);
        log.Property(p => p.Type).HasConversion<int>();
        log.Property(p => p.Name).HasMaxLength(512);
        log.Property(p => p.Level).HasMaxLength(32);
        log.Property(p => p.Message).HasMaxLength(4096);
        log.Property(p => p.Stack);
        log.Property(p => p.Value);
        log.Property(p => p.Url).HasMaxLength(2048);
        log.Property(p => p.TraceId);
        log.Property(p => p.SessionId).HasMaxLength(128);
        log.Property(p => p.Release).HasMaxLength(128);
        log.Property(p => p.UserAgent).HasMaxLength(1024);
        log.Property(p => p.RemoteIp).HasMaxLength(64);
        log.Property(p => p.Properties);
        log.Property(p => p.Breadcrumbs);
        log.Property(p => p.Timestamp);
        log.Property(p => p.ReceivedAt);
        log.Property(p => p.ExpireAt);
        log.Property(p => p.Fingerprint).HasMaxLength(64);

        // Per-application recent-events listing. It carries what a frontend's page counts by, so those reads stay off the
        // wide rows (§8.27). Core references no provider, so the INCLUDE is the providers' own annotation, by name; each
        // ignores the other's (SQLite has none). Type is in the key, not only included, so the index has a name of its
        // own: an upgrade creates it beside the plain (Application, Timestamp) index it replaces, never in its place.
        string[] included = [nameof(ClientEventLog.SessionId), nameof(ClientEventLog.Release), nameof(ClientEventLog.Fingerprint)];
        log.HasIndex(p => new { p.Application, p.Timestamp, p.Type })
            .HasAnnotation("Npgsql:IndexInclude", included)
            .HasAnnotation("SqlServer:Include", included);

        // Filter the event stream by kind.
        log.HasIndex(p => new { p.Type, p.Timestamp });

        // The stored events of one issue in one application, newest first.
        log.HasIndex(p => new { p.Application, p.Fingerprint, p.Timestamp });

        // Session-timeline query (all events for one browser session, chronological).
        log.HasIndex(p => new { p.SessionId, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddErrorGroupEntity(ModelBuilder modelBuilder, string? schema)
    {
        var group = modelBuilder.Entity<ErrorGroup>();

        group.Property(p => p.Id);
        group.HasKey(p => p.Id);

        group.Property(p => p.Fingerprint).HasMaxLength(64);
        group.Property(p => p.Source).HasConversion<int>();
        group.Property(p => p.Kind).HasConversion<int>();
        group.Property(p => p.ExceptionType).HasMaxLength(512);
        group.Property(p => p.Title).HasMaxLength(512);
        group.Property(p => p.Culprit).HasMaxLength(512);
        group.Property(p => p.StatusCode);
        group.Property(p => p.Application).HasMaxLength(200);
        group.Property(p => p.FirstSeenAt);
        group.Property(p => p.LastSeenAt);
        group.Property(p => p.Count);
        group.Property(p => p.LastSample);
        group.Property(p => p.SampleTraceId);
        group.Property(p => p.FirstSeenVersion).HasMaxLength(200);
        group.Property(p => p.LastSeenVersion).HasMaxLength(200);
        group.Property(p => p.Environment).HasMaxLength(200);
        group.Property(p => p.RecentSamples);
        group.Property(p => p.Status).HasConversion<int>();
        group.Property(p => p.StatusChangedAt);
        group.Property(p => p.ExpireAt);

        // One row per fingerprint — the upsert lookup key and the URL id.
        group.HasIndex(p => p.Fingerprint).IsUnique();

        // Issues list: filter by source/status, order by recency.
        group.HasIndex(p => new { p.Source, p.Status, p.LastSeenAt });

        // ExpirationCleanup range scan on expiry.
        group.HasIndex(p => p.ExpireAt);

        group.Metadata.SetSchema(schema);
    }

    public static void AddErrorGroupReleaseEntity(ModelBuilder modelBuilder, string? schema)
    {
        var release = modelBuilder.Entity<ErrorGroupRelease>();

        release.Property(p => p.Id);
        release.HasKey(p => p.Id);

        release.Property(p => p.ErrorGroupId);
        release.Property(p => p.Application).HasMaxLength(200).IsRequired();
        release.Property(p => p.Release).HasMaxLength(200).IsRequired();
        release.Property(p => p.FirstSeenAt);

        release.HasOne<ErrorGroup>()
            .WithMany()
            .HasForeignKey(p => p.ErrorGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // Not unique: a case-insensitive database would refuse "1.0-RC" beside "1.0-rc", and a browser sends both if it
        // likes. The aggregator is the only writer and compares in memory.
        release.HasIndex(p => p.ErrorGroupId);

        release.Metadata.SetSchema(schema);
    }

    public static void AddErrorOccurrenceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var occurrence = modelBuilder.Entity<ErrorOccurrence>();

        occurrence.Property(p => p.Id);
        occurrence.HasKey(p => p.Id);

        occurrence.Property(p => p.Source).HasConversion<int>();
        occurrence.Property(p => p.Kind).HasConversion<int>();
        occurrence.Property(p => p.ExceptionType).HasMaxLength(512);
        occurrence.Property(p => p.Message).HasMaxLength(4096);
        occurrence.Property(p => p.Stack);
        occurrence.Property(p => p.Culprit).HasMaxLength(512);
        occurrence.Property(p => p.StatusCode);
        occurrence.Property(p => p.TraceId);
        occurrence.Property(p => p.JobId);
        occurrence.Property(p => p.Application).HasMaxLength(200);
        occurrence.Property(p => p.Version).HasMaxLength(200);
        occurrence.Property(p => p.Environment).HasMaxLength(200);
        occurrence.Property(p => p.Timestamp);

        // The aggregator drains oldest-first; the orphan sweep ranges on the same column.
        occurrence.HasIndex(p => p.Timestamp);

        occurrence.Metadata.SetSchema(schema);
    }

    public static void AddSloDefinitionEntity(ModelBuilder modelBuilder, string? schema)
    {
        var slo = modelBuilder.Entity<SloDefinition>();

        slo.Property(p => p.Id);
        slo.HasKey(p => p.Id);

        slo.Property(p => p.Name).HasMaxLength(200);
        slo.Property(p => p.Kind).HasConversion<int>();
        slo.Property(p => p.Dimension).HasMaxLength(200);
        slo.Property(p => p.Application).HasMaxLength(200);
        slo.Property(p => p.TargetValue);
        slo.Property(p => p.Percentile);
        slo.Property(p => p.WindowSeconds);
        slo.Property(p => p.Enabled);
        slo.Property(p => p.TagFilter).HasMaxLength(512);
        slo.Property(p => p.SecondaryMetric).HasMaxLength(128);
        slo.Property(p => p.SecondaryTagFilter).HasMaxLength(512);
        slo.Property(p => p.RatioTag).HasMaxLength(64);
        slo.Property(p => p.GoodValues).HasMaxLength(512);
        slo.Property(p => p.BadValues).HasMaxLength(512);
        slo.Property(p => p.BaselineDays);
        slo.Property(p => p.Comparison).HasConversion<int>();
        slo.Property(p => p.GaugeAggregate).HasConversion<int>();
        slo.Property(p => p.CreatedAt);
        slo.Property(p => p.UpdatedAt);

        // Lookup for the config-seed / command upsert existence check. Not unique at the DB level —
        // nullable Application/Percentile make NULL-uniqueness diverge across providers (Postgres treats
        // NULLs as distinct, SqlServer as equal), so uniqueness is enforced in the seed/command layer
        // (query-by-key then upsert), mirroring the ErrorGroupAggregator's fingerprint upsert.
        slo.HasIndex(p => new { p.Kind, p.Dimension, p.Application });

        slo.Metadata.SetSchema(schema);
    }

    public static void AddSloEvaluationEntity(ModelBuilder modelBuilder, string? schema)
    {
        var eval = modelBuilder.Entity<SloEvaluation>();

        // PK is the owning definition id — one rolling-status row per objective (1:1), upserted each tick. It is
        // the FK (caller-supplied), NOT auto-generated, so it must not be a SqlServer IDENTITY column.
        eval.Property(p => p.SloDefinitionId).ValueGeneratedNever();
        eval.HasKey(p => p.SloDefinitionId);

        eval.Property(p => p.Attainment);
        eval.Property(p => p.BudgetRemaining);
        eval.Property(p => p.BurnRateShort);
        eval.Property(p => p.BurnRateLong);
        eval.Property(p => p.State).HasConversion<int>();
        eval.Property(p => p.AcknowledgedUntil);
        eval.Property(p => p.LastEvaluatedAt);

        eval.Metadata.SetSchema(schema);
    }

    public static void AddMetricPointEntity(ModelBuilder modelBuilder, string? schema)
    {
        var point = modelBuilder.Entity<MetricPoint>();

        point.Property(p => p.Id);
        point.HasKey(p => p.Id);

        point.Property(p => p.Instrument).HasMaxLength(128);
        point.Property(p => p.Application).HasMaxLength(128);
        point.Property(p => p.Version).HasMaxLength(128);
        point.Property(p => p.Tags).HasMaxLength(512);
        point.Property(p => p.Tier).HasConversion<int>();
        point.Property(p => p.BucketStart);
        point.Property(p => p.Count);
        point.Property(p => p.Sum);
        point.Property(p => p.Min);
        point.Property(p => p.Max);
        point.Property(p => p.Buckets).HasMaxLength(512);
        point.Property(p => p.Bounds).HasMaxLength(256);
        point.Property(p => p.Compacted);

        // Reads: one instrument, one tier, a time range.
        point.HasIndex(p => new { p.Instrument, p.Tier, p.BucketStart });

        // The rollup's scans: uncompacted rows of a tier, oldest bucket first.
        point.HasIndex(p => new { p.Tier, p.Compacted, p.BucketStart });

        point.Metadata.SetSchema(schema);
    }

    public static void AddMetricInstrumentEntity(ModelBuilder modelBuilder, string? schema)
    {
        var instrument = modelBuilder.Entity<MetricInstrument>();

        // The PK is the instrument name — caller-supplied, never generated.
        instrument.Property(p => p.Name).HasMaxLength(128).ValueGeneratedNever();
        instrument.HasKey(p => p.Name);

        instrument.Property(p => p.Meter).HasMaxLength(128);
        instrument.Property(p => p.Kind).HasConversion<int>();
        instrument.Property(p => p.Unit).HasMaxLength(32);
        instrument.Property(p => p.Description).HasMaxLength(256);
        instrument.Property(p => p.Bounds).HasMaxLength(256);
        instrument.Property(p => p.TagKeys).HasMaxLength(256);
        instrument.Property(p => p.FirstSeenAt);
        instrument.Property(p => p.LastSeenAt);
        instrument.Property(p => p.CollapsedAt);
        instrument.Property(p => p.CollapsedTags).HasMaxLength(256);

        instrument.Metadata.SetSchema(schema);
    }

    public static void AddMetricBoardTileEntity(ModelBuilder modelBuilder, string? schema)
    {
        var tile = modelBuilder.Entity<MetricBoardTile>();

        tile.Property(p => p.Id);
        tile.HasKey(p => p.Id);

        tile.Property(p => p.BoardId);
        tile.Property(p => p.Name).HasMaxLength(200);
        tile.Property(p => p.Position);
        tile.Property(p => p.Instrument).HasMaxLength(128);
        tile.Property(p => p.Application).HasMaxLength(200);
        tile.Property(p => p.TagFilter).HasMaxLength(512);
        tile.Property(p => p.Kind).HasConversion<int>();
        tile.Property(p => p.ChartQuery).HasMaxLength(2000);
        tile.Property(p => p.SloDefinitionId);
        tile.Property(p => p.RatioTag).HasMaxLength(64);
        tile.Property(p => p.GoodValues).HasMaxLength(512);
        tile.Property(p => p.BadValues).HasMaxLength(512);
        tile.Property(p => p.GaugeAggregate).HasConversion<int>();
        tile.Property(p => p.StatusRule).HasConversion<int>();
        tile.Property(p => p.Comparison).HasConversion<int>();
        tile.Property(p => p.Threshold);
        tile.Property(p => p.BaselineDays);
        tile.Property(p => p.MaxDeviation);
        tile.Property(p => p.DeviationDirection).HasConversion<int>();
        tile.Property(p => p.CreatedAt);
        tile.Property(p => p.UpdatedAt);

        // A board is a handful of rows read whole, in board order. Names are NOT unique: only the config seeds are kept
        // apart (MetricBoardOptions rejects a repeat), the dashboard may create a tile under any name, and the seeder skips
        // a seed whose name a stored tile already has. No unique index, as for SloDefinition (NULL-uniqueness differs
        // across providers). A board read filters by board first, then orders; the Default board's tiles have a null
        // BoardId, which both providers index.
        tile.HasIndex(p => new { p.BoardId, p.Position, p.Id });

        tile.Metadata.SetSchema(schema);
    }

    public static void AddMetricBoardEntity(ModelBuilder modelBuilder, string? schema)
    {
        var board = modelBuilder.Entity<MetricBoard>();

        board.Property(p => p.Id);
        board.HasKey(p => p.Id);

        board.Property(p => p.Name).HasMaxLength(200);
        board.Property(p => p.Description).HasMaxLength(500);
        board.Property(p => p.Position);
        board.Property(p => p.Application).HasMaxLength(200);
        board.Property(p => p.IsDefault);
        board.Property(p => p.SeedKey).HasMaxLength(200);
        board.Property(p => p.CreatedAt);
        board.Property(p => p.UpdatedAt);
        board.Property(p => p.CreatedBy).HasMaxLength(200);

        // At most MetricBoardValidation.MaxBoards rows, always read whole. No unique index on Name: uniqueness ignores
        // case, which a collation decides differently per provider, so the command service and the seeder enforce it in
        // memory under the warp:metric-board lock (the SLO seeder's rule).
        board.Metadata.SetSchema(schema);
    }

    public static void AddMetricAnnotationEntity(ModelBuilder modelBuilder, string? schema)
    {
        var annotation = modelBuilder.Entity<MetricAnnotation>();

        annotation.Property(p => p.Id);
        annotation.HasKey(p => p.Id);

        annotation.Property(p => p.Target).HasConversion<int>();
        annotation.Property(p => p.Instrument).HasMaxLength(128);
        annotation.Property(p => p.TagFilter).HasMaxLength(512);
        annotation.Property(p => p.SloDefinitionId);
        annotation.Property(p => p.Note).HasMaxLength(500);
        annotation.Property(p => p.Author).HasMaxLength(200);
        annotation.Property(p => p.StartsAt);
        annotation.Property(p => p.EndsAt);
        annotation.Property(p => p.AcknowledgedNoise);
        annotation.Property(p => p.CreatedAt);
        annotation.Property(p => p.UpdatedAt);

        // Reads are per target and overlap a window: a chart / the board reads by instrument, the SLO page by objective.
        annotation.HasIndex(p => new { p.Instrument, p.StartsAt });
        annotation.HasIndex(p => p.SloDefinitionId);

        annotation.Metadata.SetSchema(schema);
    }

    public static void AddWebhookDeliveryEntity(ModelBuilder modelBuilder, string? schema)
    {
        var delivery = modelBuilder.Entity<WebhookDelivery>();

        delivery.Property(p => p.Id);
        delivery.HasKey(p => p.Id);

        // Column caps mirror the SendAsync build choke point's clamp in the WebhookDispatcher (the single
        // place a WebhookDelivery row is built from caller input) so an over-long caller value clamps before
        // insert and never fails the row write. Only capped columns carry a length. HeadersJson, PayloadJson,
        // the converted RetrySchedule, and SuccessCodesJson hold unbounded content.
        delivery.Property(p => p.EventType).HasMaxLength(200).IsRequired();
        delivery.Property(p => p.EventId).HasMaxLength(200).IsRequired();
        delivery.Property(p => p.Url).HasMaxLength(2048).IsRequired();
        delivery.Property(p => p.HeadersJson);
        delivery.Property(p => p.GroupName).HasMaxLength(200);
        delivery.Property(p => p.Reference).HasMaxLength(200);
        delivery.Property(p => p.PayloadJson).IsRequired();
        delivery.Property(p => p.SigningMode).HasConversion<int>();
        delivery.Property(p => p.Secret).HasMaxLength(512);
        delivery.Property(p => p.RetrySchedule).HasConversion(RetryScheduleConverter.Converter, RetryScheduleConverter.Comparer);
        delivery.Property(p => p.SuccessCodesJson);
        delivery.Property(p => p.Status).HasConversion<int>();
        delivery.Property(p => p.AttemptCount);
        delivery.Property(p => p.ExhaustedCallbackPending);
        delivery.Property(p => p.NextAttemptAt);
        delivery.Property(p => p.CreatedAt);
        delivery.Property(p => p.Application).HasMaxLength(200);
        delivery.Property(p => p.ExpireAt);
        delivery.Property(p => p.LastStatusCode);
        delivery.Property(p => p.LastFailureReason).HasConversion<int?>();
        delivery.Property(p => p.LastAttemptAt);
        delivery.Property(p => p.TrackEndpointHealth);
        delivery.Property(p => p.DedupeKey).HasMaxLength(64);

        // Unbounded like Job.Queue, which it is copied into: a cap here would be a limit the job queue does not have.
        delivery.Property(p => p.Queue);

        // Dedupe (8.1): unique among the rows that carry a key. EF Core's SQL Server provider filters a unique
        // index on a nullable column to non-null values, and PostgreSQL treats nulls as distinct, so deliveries
        // sent without deduplication (null key) never collide on either provider.
        delivery.HasIndex(p => p.DedupeKey).IsUnique();

        // Endpoint health (8.1): a group's parked deliveries oldest first (release, probe, parked count) and the
        // endpoints page's per-group status counts.
        delivery.HasIndex(p => new { p.GroupName, p.Status, p.CreatedAt });

        // Status filtering + display of the pending/next-attempt band.
        delivery.HasIndex(p => new { p.Status, p.NextAttemptAt });

        // Host lookup by its own subscription/definition reference.
        delivery.HasIndex(p => p.Reference);

        // Deliveries-by-event-type listing, newest first.
        delivery.HasIndex(p => new { p.EventType, p.CreatedAt });

        // ExpirationCleanup count-trim orders the settled set by CreatedAt globally (the composite
        // (EventType, CreatedAt) index can't serve a cross-event-type sort). A dedicated CreatedAt index
        // gives the sweep a pre-sorted scan — Pending rows are the residual predicate, not a sort key.
        delivery.HasIndex(p => p.CreatedAt);

        // ExpirationCleanup range scan on expiry.
        delivery.HasIndex(p => p.ExpireAt);

        delivery.Metadata.SetSchema(schema);
    }

    public static void AddWebhookEndpointEntity(ModelBuilder modelBuilder, string? schema)
    {
        var endpoint = modelBuilder.Entity<WebhookEndpoint>();

        endpoint.Property(p => p.Name).HasMaxLength(200);
        endpoint.HasKey(p => p.Name);

        endpoint.Property(p => p.State).HasConversion<int>();
        endpoint.Property(p => p.FailingSince);
        endpoint.Property(p => p.LastSuccessAt);
        endpoint.Property(p => p.LastFailureAt);
        endpoint.Property(p => p.NextProbeAt);
        endpoint.Property(p => p.StillFailingNotifiedAt);
        endpoint.Property(p => p.CreatedAt);

        // The endpoint monitor's due-probe scan: failing endpoints by next probe time.
        endpoint.HasIndex(p => new { p.State, p.NextProbeAt });

        endpoint.Metadata.SetSchema(schema);
    }

    public static void AddApplicationInstanceEntity(ModelBuilder modelBuilder, string? schema)
    {
        var instance = modelBuilder.Entity<ApplicationInstance>();

        instance.Property(p => p.Id);
        instance.HasKey(p => p.Id);

        instance.Property(p => p.ApplicationName).HasMaxLength(200).IsRequired();
        instance.Property(p => p.MachineName).HasMaxLength(256).IsRequired();
        instance.Property(p => p.StartedAt);
        instance.Property(p => p.LastHeartbeatAt);
        instance.Property(p => p.CpuUsagePercent);
        instance.Property(p => p.MemoryWorkingSetBytes);
        instance.Property(p => p.Version).HasMaxLength(200);
        instance.Property(p => p.Environment).HasMaxLength(200);

        // Applications overview: instances grouped by application.
        instance.HasIndex(p => p.ApplicationName);

        // ExpirationCleanup stale-instance sweep by last heartbeat.
        instance.HasIndex(p => p.LastHeartbeatAt);

        instance.Metadata.SetSchema(schema);
    }

    public static void AddApplicationInstanceLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<ApplicationInstanceLog>();

        log.Property(p => p.Id);
        log.HasKey(p => p.Id);

        // InstanceId is a soft reference (Server.Id OR ApplicationInstance.Id) — no FK, like JobLog.
        log.Property(p => p.InstanceId);
        log.Property(p => p.ApplicationName).HasMaxLength(200).IsRequired();
        log.Property(p => p.Timestamp);
        log.Property(p => p.EventType).HasConversion<int>();
        log.Property(p => p.Message).HasMaxLength(4096);
        log.Property(p => p.ExpireAt);

        // Per-instance lifecycle timeline, newest first.
        log.HasIndex(p => new { p.InstanceId, p.Timestamp });

        // Per-application lifecycle timeline.
        log.HasIndex(p => new { p.ApplicationName, p.Timestamp });

        // ExpirationCleanup range scan on expiry.
        log.HasIndex(p => p.ExpireAt);

        log.Metadata.SetSchema(schema);
    }

    public static void AddApplicationDeployEntity(ModelBuilder modelBuilder, string? schema)
    {
        var deploy = modelBuilder.Entity<ApplicationDeploy>();

        deploy.Property(p => p.Id);
        deploy.HasKey(p => p.Id);

        deploy.Property(p => p.Application).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.Version).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.Environment).HasMaxLength(200).IsRequired();
        deploy.Property(p => p.FirstSeenAt);

        // InstanceId is a soft reference (Server.Id OR ApplicationInstance.Id) — no FK, the instance is swept
        // long before its deploy record.
        deploy.Property(p => p.InstanceId);
        deploy.Property(p => p.InstanceName).HasMaxLength(256);

        // One deploy per (application, environment, version): the race between two instances of a new version
        // registering at once is settled here, and the loser treats its duplicate-key error as "already recorded".
        deploy.HasIndex(p => new { p.Application, p.Environment, p.Version }).IsUnique();

        // Deploy history for one application within a time range, newest first.
        deploy.HasIndex(p => new { p.Application, p.FirstSeenAt });

        // Deploy history across applications, and the retention sweep.
        deploy.HasIndex(p => p.FirstSeenAt);

        deploy.Metadata.SetSchema(schema);
    }

    public static void AddSentMessageEntity(ModelBuilder modelBuilder, string? schema)
    {
        var sent = modelBuilder.Entity<SentMessage>();

        sent.Property(p => p.Id).ValueGeneratedNever();
        sent.HasKey(p => p.Id);

        sent.Property(p => p.QueueId).HasMaxLength(ReceivedMessageLimits.QueueId).IsRequired();
        sent.Property(p => p.SentAt);
        sent.Property(p => p.JobId);
        sent.Property(p => p.MessageId).HasMaxLength(ReceivedMessageLimits.MessageId);
        sent.Property(p => p.TypeName).HasMaxLength(ReceivedMessageLimits.TypeName);
        sent.Property(p => p.DurationMs);

        // The retention sweep (all queues, oldest first).
        sent.HasIndex(p => p.SentAt);

        // The queue page's sent list: one queue, newest first, keyset on (SentAt, Id).
        sent.HasIndex(p => new { p.QueueId, p.SentAt, p.Id });

        sent.Metadata.SetSchema(schema);
    }

    public static void AddReceivedMessageEntity(ModelBuilder modelBuilder, string? schema)
    {
        var received = modelBuilder.Entity<ReceivedMessage>();

        // The id is computed by the receiver (a UUIDv5 of source and message), never generated: a duplicate
        // delivery must collide on the primary key.
        received.Property(p => p.Id).ValueGeneratedNever();
        received.HasKey(p => p.Id);

        received.Property(p => p.Source).HasMaxLength(2048).IsRequired();
        received.Property(p => p.ReceivedAt);
        received.Property(p => p.QueueId).HasMaxLength(ReceivedMessageLimits.QueueId);
        received.Property(p => p.JobId);
        received.Property(p => p.MessageId).HasMaxLength(ReceivedMessageLimits.MessageId);
        received.Property(p => p.TypeName).HasMaxLength(ReceivedMessageLimits.TypeName);
        received.Property(p => p.SentAt);

        // The retention sweep (all queues, oldest first).
        received.HasIndex(p => p.ReceivedAt);

        // The queue page's recent messages: one queue, newest first, keyset on (ReceivedAt, Id) — a seek, not a scan.
        received.HasIndex(p => new { p.QueueId, p.ReceivedAt, p.Id });

        received.Metadata.SetSchema(schema);
    }

    public static void AddBackgroundServiceLogEntity(ModelBuilder modelBuilder, string? schema)
    {
        var log = modelBuilder.Entity<BackgroundServiceLog>();

        log.Property(p => p.Id).ValueGeneratedOnAdd();
        log.HasKey(p => p.Id);

        log.Property(p => p.ServerId);
        log.Property(p => p.ServiceName).HasMaxLength(256).IsRequired();
        log.Property(p => p.Timestamp);
        log.Property(p => p.Level).HasConversion<int>();
        log.Property(p => p.Source).HasConversion<int>();
        log.Property(p => p.Message).HasMaxLength(4096).IsRequired();
        log.Property(p => p.ExceptionType).HasMaxLength(512);
        log.Property(p => p.ExceptionMessage).HasMaxLength(4096);

        // Cascade from Instance: when an instance row is removed, all its logs go with it.
        // This is the ONLY cascade in the background-services feature.
        log.HasOne<BackgroundServiceInstance>()
            .WithMany()
            .HasForeignKey(p => new { p.ServerId, p.ServiceName })
            .OnDelete(DeleteBehavior.Cascade);

        // FK → Server via nav property. Restrict (same reasoning as Instance/Lease) —
        // Logs are removed via the Instance cascade above before Server itself is deleted.
        log.HasOne(p => p.Server)
            .WithMany()
            .HasForeignKey(p => p.ServerId)
            .OnDelete(DeleteBehavior.Restrict);

        // Dashboard log-tail query: range scan for a specific instance, ordered newest-first.
        log.HasIndex(p => new { p.ServerId, p.ServiceName, p.Id });

        // Dashboard log-tail query filtered by service name only (cross-server view): range scan
        // on ServiceName with descending Id so the DB can return the N newest rows without a sort.
        log.HasIndex(p => new { p.ServiceName, p.Id })
            .IsDescending(false, true);

        log.Metadata.SetSchema(schema);
    }
}
