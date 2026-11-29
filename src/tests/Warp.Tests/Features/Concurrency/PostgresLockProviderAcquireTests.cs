using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Warp.Provider.PostgreSql;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Features.Concurrency;

// What a contended acquire WITH a timeout sends to PostgreSQL (#383). Medallion's multiplexed path
// tries pg_try_advisory_lock on a pooled connection first and, when the lock is busy, closes that
// connection and reopens it for a blocking pg_advisory_lock: two lock calls and two pool returns,
// each return paying the seven-statement reset. The rate-limit lock (5 s) and the recurring-job
// registration lock take this path on every acquire under contention. The commands are read from
// Npgsql's own tracing, filtered to this test's trace, so parallel tests on the container cannot
// leak into the count. PostgreSQL-only: SQL Server's provider has no multiplexed path.
[Trait("Category", "PostgreSql")]
public sealed class PostgresLockProviderAcquireTests : IAsyncLifetime, IClassFixture<PostgreSqlClassFixture>
{
    private readonly PostgreSqlClassFixture _fixture;

    public PostgresLockProviderAcquireTests(PostgreSqlClassFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task TryAcquireAsync_ContendedWithTimeout_IssuesOneBlockingLockCall()
    {
        var key = $"warp:test:acquire:{Guid.NewGuid():N}";
        var waiterApplication = $"warp-acquire-{Guid.NewGuid():N}";
        var waiter = new PostgresLockProvider(WithApplicationName(waiterApplication), NullLogger<PostgresLockProvider>.Instance);
        var holder = new PostgresLockProvider(WithApplicationName($"warp-holder-{Guid.NewGuid():N}"), NullLogger<PostgresLockProvider>.Instance);

        // Warm the waiter the way production is warm: an earlier acquire leaves a pooled
        // multiplexed connection behind, which is what the opportunistic try runs on.
        await using (await waiter.TryAcquireAsync(key, TimeSpan.FromSeconds(5), TestCancellation))
        {
        }

        var held = await holder.TryAcquireAsync(key, TimeSpan.Zero, TestCancellation);
        held.ShouldNotBeNull();

        try
        {
            using var recorder = new NpgsqlCommandRecorder();

            var waiting = recorder.Run(() => waiter.TryAcquireAsync(key, TimeSpan.FromSeconds(8), TestCancellation));
            await WaitUntilBlockedAsync(waiterApplication);

            await held.DisposeAsync();
            held = null;

            var acquired = await waiting;
            acquired.ShouldNotBeNull();
            await acquired.DisposeAsync();

            var lockCalls = recorder.Commands
                .Where(x => x.Contains("advisory_lock", StringComparison.Ordinal))
                .ToList();
            lockCalls.ShouldHaveSingleItem();
            lockCalls[0].ShouldNotContain("pg_try_advisory_lock");
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }
        }
    }

    private static CancellationToken TestCancellation => Xunit.TestContext.Current.CancellationToken;

    private string WithApplicationName(string applicationName) =>
        new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { ApplicationName = applicationName }.ConnectionString;

    // Polls the server until the waiter's session is queued on an advisory lock, so the holder is
    // released only once the blocking call is in flight.
    private async Task WaitUntilBlockedAsync(string waiterApplication)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(TestCancellation);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*)
            FROM pg_locks l
            JOIN pg_stat_activity a ON a.pid = l.pid
            WHERE l.locktype = 'advisory'
              AND NOT l.granted
              AND a.application_name = @app
            """;
        command.Parameters.AddWithValue("app", waiterApplication);

        while ((long)(await command.ExecuteScalarAsync(TestCancellation))! == 0)
        {
            TestCancellation.ThrowIfCancellationRequested();
        }
    }

    private sealed class NpgsqlCommandRecorder : IDisposable
    {
        private readonly ActivitySource _source = new($"Warp.Tests.LockAcquire.{Guid.NewGuid():N}");
        private readonly ActivityListener _listener;
        private readonly ConcurrentQueue<string> _commands = new();
        private ActivityTraceId _traceId;

        public NpgsqlCommandRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = x => string.Equals(x.Name, "Npgsql", StringComparison.Ordinal) || x == _source,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Record,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<string> Commands => [.. _commands];

        // Starts the acquire under a root activity of its own; the Npgsql command activities it
        // causes inherit that trace through the async flow, and nothing else on the process does.
        public Task<T> Run<T>(Func<Task<T>> action)
        {
            // Stopped once the call has started, not when it ends: the async flow has already captured
            // the root as its current activity, which is all the trace filter needs.
            var root = _source.StartActivity("acquire", ActivityKind.Internal, parentContext: default)!;
            _traceId = root.TraceId;

            try
            {
                return action();
            }
            finally
            {
                root.Stop();
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _source.Dispose();
        }

        private void Record(Activity activity)
        {
            if (activity.Source == _source || activity.TraceId != _traceId)
            {
                return;
            }

            // Matched on every string tag rather than one named key, so a rename of Npgsql's
            // statement attribute cannot turn this into a test that sees no commands and passes.
            _commands.Enqueue(string.Join(' ', activity.TagObjects.Select(x => x.Value as string ?? string.Empty)));
        }
    }
}
