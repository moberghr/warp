using System.Data.Common;
using System.Diagnostics;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// The run's own database container (PostgreSQL, or SQL Server when the image is one; never a shared container) and a
/// fresh database per trial, so global keys such as <c>stats:succeeded</c> belong to one trial alone. A passing
/// trial's database is dropped; a failing one is kept until the container goes, at the end of the run.
/// </summary>
public sealed class SuiteDatabase : IAsyncDisposable
{
    private static readonly string[] DurableSettings = ["-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on"];
    private readonly IDatabaseContainer _container;

    private SuiteDatabase(IDatabaseContainer container, SuiteProviderKind kind)
    {
        _container = container;
        Kind = kind;
    }

    public string Image { get; private init; } = string.Empty;

    public SuiteProviderKind Kind { get; }

    public static async Task<SuiteDatabase> StartAsync(string image)
    {
        // A fixed host port, so a restarted container (scenario 6) comes back at the same address. The PostgreSQL module
        // turns fsync, full-page writes and synchronous commit off; a killed container then loses commits a worker was
        // told had landed, so they are turned back on (a later -c wins).
        var kind = SuiteProvider.FromImage(image);
        IDatabaseContainer container = kind == SuiteProviderKind.PostgreSql
            ? new PostgreSqlBuilder(image)
                .WithPortBinding(FreePort(), PostgreSqlBuilder.PostgreSqlPort)
                .WithCommand(DurableSettings)
                .Build()
            : new MsSqlBuilder(image)
                .WithPortBinding(FreePort(), MsSqlBuilder.MsSqlPort)
                .Build();
        await container.StartAsync();

        return new SuiteDatabase(container, kind) { Image = image };
    }

    public async Task<string> CreateAsync(string name)
    {
        if (Kind == SuiteProviderKind.SqlServer)
        {
            await ExecuteOnServerAsync($"CREATE DATABASE [{name}]");

            // The controller reads under snapshot isolation (Trial.QueryAsync); the workers keep read committed.
            await ExecuteOnServerAsync($"ALTER DATABASE [{name}] SET ALLOW_SNAPSHOT_ISOLATION ON");

            return new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = name }.ConnectionString;
        }

        await ExecuteOnServerAsync($"CREATE DATABASE \"{name}\"");

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ToString();
    }

    public async Task DropAsync(string name)
    {
        SuiteProvider.ClearPools();
        await ExecuteOnServerAsync(Kind == SuiteProviderKind.SqlServer
            ? $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END"
            : $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
    }

    /// <summary>
    /// Kills the container's processes with SIGKILL (a crash: no shutdown checkpoint, every connection gone without a
    /// goodbye) and returns once Docker reports it done. Docker's CLI, since Testcontainers stops only cleanly.
    /// </summary>
    public async Task KillAsync()
    {
        using var docker = Process.Start(new ProcessStartInfo("docker", ["kill", "--signal", "KILL", _container.Id])
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("docker kill: the process did not start");
        var error = await docker.StandardError.ReadToEndAsync();
        await docker.WaitForExitAsync();
        if (docker.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker kill exited {docker.ExitCode}: {error.Trim()}");
        }
    }

    /// <summary>Runs a command inside the database container (as root) and returns its exit code and standard output.</summary>
    public async Task<(long ExitCode, string Output)> ExecAsync(params string[] command)
    {
        var result = await _container.ExecAsync(command);

        return (result.ExitCode ?? -1, result.Stdout);
    }

    /// <summary>Starts the killed container again and returns once it accepts connections.</summary>
    public async Task StartAgainAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    // Names are the suite's own (never input), so they are written into the statement.
    private async Task ExecuteOnServerAsync(string sql)
    {
        await using DbConnection connection = Kind == SuiteProviderKind.SqlServer
            ? new SqlConnection(_container.GetConnectionString())
            : new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();

        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
