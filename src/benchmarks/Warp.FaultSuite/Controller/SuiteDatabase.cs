using Npgsql;
using Testcontainers.PostgreSql;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// The run's own PostgreSQL container (never a shared one) and a fresh database per trial, so global keys such
/// as <c>stats:succeeded</c> belong to one trial alone. A passing trial's database is dropped; a failing one is
/// kept until the container goes, at the end of the run.
/// </summary>
public sealed class SuiteDatabase : IAsyncDisposable
{
    private readonly PostgreSqlContainer _container;

    private SuiteDatabase(PostgreSqlContainer container) => _container = container;

    public string Image { get; private init; } = string.Empty;

    public static async Task<SuiteDatabase> StartAsync(string image)
    {
        var container = new PostgreSqlBuilder()
            .WithImage(image)
            .Build();
        await container.StartAsync();

        return new SuiteDatabase(container) { Image = image };
    }

    public async Task<string> CreateAsync(string name)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{name}\"";
        await command.ExecuteNonQueryAsync();

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ToString();
    }

    public async Task DropAsync(string name)
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)";
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
