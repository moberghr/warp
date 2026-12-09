using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Warp.Core.Data.Entities;

namespace Warp.Provider.Sqlite;

/// <summary>
/// The cluster-wide task statements (rule 6.23), built once from the model's resolved names, as the host's naming
/// convention left them. The SQLite twin of the PostgreSQL and SQL Server statements: the same rules, in the same
/// order.
/// <para>
/// Time: every process is on one host, so the host's clock is the database's clock (rule 2.20). The provider reads
/// it once per call and passes it in: <c>@now</c> as a DateTime parameter, which Microsoft.Data.Sqlite writes as
/// the same text EF writes, and <c>@nowMs</c> as Unix milliseconds for the grid arithmetic. A computed instant is
/// written back in EF's text form (<see cref="Instant"/>), so text comparisons between the two order correctly.
/// SQLite's own <c>datetime('now')</c> is never used: its text has a different precision from EF's.
/// </para>
/// </summary>
internal sealed class SqliteClusterTaskSql
{
    private SqliteClusterTaskSql(string due, string claim, string report, string request, string requestMark, string renew, string complete, string register)
    {
        Due = due;
        Claim = claim;
        Report = report;
        Request = request;
        RequestMark = requestMark;
        Renew = renew;
        Complete = complete;
        Register = register;
    }

    /// <summary>The named tasks a claim takes, and whether each was due by its schedule (not only by a request).</summary>
    public string Due { get; }

    /// <summary>Leases the tasks <see cref="Due"/> found (<c>@due</c>, a JSON array of names).</summary>
    public string Claim { get; }

    /// <summary>Every named task's next run and lease, with whether a pre-lease server and another live server exist.</summary>
    public string Report { get; }

    public string Request { get; }

    /// <summary>The request's second half: marks a run request when <see cref="Request"/> claimed nothing.</summary>
    public string RequestMark { get; }

    public string Renew { get; }

    public string Complete { get; }

    public string Register { get; }

    public static SqliteClusterTaskSql Build(IModel model)
    {
        var task = model.FindEntityType(typeof(ClusterTask))
            ?? throw new InvalidOperationException("ClusterTask entity not registered in the model.");
        var server = model.FindEntityType(typeof(Server))
            ?? throw new InvalidOperationException("Server entity not registered in the model.");

        var table = SqliteNames.Table(task);
        var serverTable = SqliteNames.Table(server);
        var name = SqliteNames.Column(task, nameof(ClusterTask.Name));
        var interval = SqliteNames.Column(task, nameof(ClusterTask.IntervalSeconds));
        var next = SqliteNames.Column(task, nameof(ClusterTask.NextRunAt));
        var lease = SqliteNames.Column(task, nameof(ClusterTask.LeaseUntil));
        var claimedBy = SqliteNames.Column(task, nameof(ClusterTask.ClaimedBy));
        var claimedAt = SqliteNames.Column(task, nameof(ClusterTask.ClaimedAt));
        var requested = SqliteNames.Column(task, nameof(ClusterTask.RunRequestedAt));
        var lastRun = SqliteNames.Column(task, nameof(ClusterTask.LastRunAt));
        var lastServer = SqliteNames.Column(task, nameof(ClusterTask.LastServerId));
        var lastStatus = SqliteNames.Column(task, nameof(ClusterTask.LastStatus));
        var lastMessage = SqliteNames.Column(task, nameof(ClusterTask.LastMessage));
        var lastDuration = SqliteNames.Column(task, nameof(ClusterTask.LastDurationMs));
        var coordination = SqliteNames.Column(server, nameof(Server.CoordinationVersion));
        var heartbeat = SqliteNames.Column(server, nameof(Server.LastHeartbeatTime));
        var serverId = SqliteNames.Column(server, nameof(Server.Id));

        // The next run is the next multiple of the interval (from the epoch) at least half an interval away, not
        // "now + interval": tasks with the same or a multiple interval then fall due at the same instant and ONE
        // claim covers them. Half an interval is the shortest lease, longer than the renewal period (a third).
        // CAST(... AS INTEGER) truncates, which is floor for these positive values (SQLite's floor() is optional).
        var grid = $"(CASE WHEN {interval} < 0.05 THEN 0.05 ELSE {interval} END)";
        var nextMs = $"CAST(round((CAST((@nowMs / 1000.0 + {grid} / 2) / {grid} AS INTEGER) + 1) * {grid} * 1000) AS INTEGER)";
        var nextRun = Instant(nextMs);

        // Never shorter than a second; @nowPlusSecond is now + 1 s, from the provider.
        var leaseUntil = $"max({nextRun}, @nowPlusSecond)";

        // One interval from now, at least a second. A task disabled mid-run has no interval: it renews by the second
        // (a NULL here cleared the lease on PostgreSQL once and let a second server claim a task still running).
        var renewMs = $"(@nowMs + CAST(round((CASE WHEN {interval} IS NULL OR {interval} < 1 THEN 1 ELSE {interval} END) * 1000) AS INTEGER))";
        var renewedUntil = Instant(renewMs);

        // No heartbeat comparison: a server from before 8.0 counts for as long as its row exists (see the PostgreSQL
        // statement). Another live server: only it can claim a task this one leaves leased. @liveSince is now minus
        // the live window, from the provider.
        var legacy = $"EXISTS (SELECT 1 FROM {serverTable} s WHERE s.{coordination} IS NULL)";
        var others = $"EXISTS (SELECT 1 FROM {serverTable} s WHERE s.{serverId} <> @server AND s.{heartbeat} >= @liveSince)";
        const string Names = "SELECT value FROM json_each(@names)";

        // SQLite has one writer: the provider runs Due, Claim and Report in one write transaction, so no other
        // server can claim between them, and nothing is skipped (there are no row locks to skip past).
        var due = $@"
            SELECT {name}, {next} <= @now
            FROM {table}
            WHERE {name} IN ({Names})
              AND {interval} IS NOT NULL
              AND ({next} <= @now OR {requested} IS NOT NULL)
              AND ({lease} IS NULL OR {lease} <= @now)";

        var claim = $@"
            UPDATE {table}
            SET {lease} = {leaseUntil},
                {claimedBy} = @server,
                {claimedAt} = @now,
                {next} = {nextRun},
                {requested} = NULL
            WHERE {name} IN (SELECT value FROM json_each(@due))";

        var report = $@"
            SELECT {name}, {next}, {lease}, {legacy}, {others}
            FROM {table}
            WHERE {name} IN ({Names})
              AND {interval} IS NOT NULL";

        var request = $@"
            UPDATE {table}
            SET {lease} = {leaseUntil},
                {claimedBy} = @server,
                {claimedAt} = @now,
                {next} = {nextRun},
                {requested} = NULL
            WHERE {name} = @name
              AND {interval} IS NOT NULL
              AND ({lease} IS NULL OR {lease} <= @now OR {claimedBy} = @server)
            RETURNING 1";

        var requestMark = $@"
            UPDATE {table}
            SET {requested} = @now
            WHERE {name} = @name";

        // A renewal only ever extends: the grid can have set the lease further out than one interval.
        var renew = $@"
            UPDATE {table}
            SET {lease} = CASE WHEN {lease} IS NOT NULL AND {lease} > {renewedUntil} THEN {lease} ELSE {renewedUntil} END
            WHERE {name} = @name
              AND {claimedBy} = @server
            RETURNING 1";

        var complete = $@"
            UPDATE {table}
            SET {lease} = NULL,
                {claimedBy} = NULL,
                {claimedAt} = NULL,
                {next} = CASE
                    WHEN @rerun = 1 OR {requested} IS NOT NULL THEN @now
                    WHEN @didWork = 1 AND {interval} IS NOT NULL THEN {nextRun}
                    ELSE {next} END,
                {requested} = NULL,
                {lastRun} = CASE WHEN @record = 1 THEN @now ELSE {lastRun} END,
                {lastServer} = CASE WHEN @record = 1 THEN @server ELSE {lastServer} END,
                {lastStatus} = CASE WHEN @record = 1 THEN @status ELSE {lastStatus} END,
                {lastMessage} = CASE WHEN @record = 1 THEN @message ELSE {lastMessage} END,
                {lastDuration} = CASE WHEN @record = 1 THEN @durationMs ELSE {lastDuration} END
            WHERE {name} = @name
              AND {claimedBy} = @server
            RETURNING {next} <= @now";

        // Insert-if-absent: a row another server inserted first becomes an update of its interval, never a unique
        // violation. Rows in name order, like PostgreSQL's. A new task is due at once (@epoch). The WHERE is SQLite's
        // required disambiguation between an upsert's ON CONFLICT and a join's ON.
        var register = $@"
            INSERT INTO {table} ({name}, {interval}, {next})
            SELECT json_extract(value, '$.n'), json_extract(value, '$.i'), @epoch
            FROM json_each(@tasks)
            WHERE 1
            ORDER BY json_extract(value, '$.n')
            ON CONFLICT ({name}) DO UPDATE SET {interval} = excluded.{interval}";

        return new SqliteClusterTaskSql(due, claim, report, request, requestMark, renew, complete, register);
    }

    // An instant given in Unix milliseconds, as EF's text for a DateTime ("yyyy-MM-dd HH:mm:ss.FFFFFFF": trailing
    // zeros of the fraction and a bare point dropped). Integer arithmetic only, so no floating-point rounding.
    private static string Instant(string milliseconds) =>
        $"rtrim(rtrim(datetime(({milliseconds}) / 1000, 'unixepoch') || '.' || printf('%03d', ({milliseconds}) % 1000), '0'), '.')";
}
