---
sidebar_position: 7
---

# Testing apps that use Warp

Your application calls `AddWarp` / `AddWarpServer` in `Program.cs`, and its own test suite boots that `Program.cs`, usually through `WebApplicationFactory`. How to keep Warp in place depends on whether a test exercises Warp.

## Tests that don't exercise Warp: `RemoveWarpHostedServices()`

Controller and API tests that mock `IMediator`, or simply never look at jobs, only need the app to start. Out of the box it would not: `AddWarpServer` starts workers, server tasks, server registration and a heartbeat, and the provider's startup checks, all of which talk to the database as soon as the host starts.

Remove them in `ConfigureTestServices`, after the app's own registrations:

```csharp
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Warp.Core.Testing;

public sealed class AppFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services => services.RemoveWarpHostedServices());
    }
}
```

`RemoveWarpHostedServices()` (namespace `Warp.Core.Testing`, in `Warp.Core`) removes every `IHostedService` that belongs to a Warp package: the worker and dispatcher hosts, server registration and the heartbeat, the server tasks, the background-service host, the counter and observability flushers, the metric-board and SLO seeders, dashboard push, and the startup checks. Your own hosted services stay. A Warp hosted service is recognised by its assembly, which every Warp package marks, not by a list, so new ones are covered.

What that gives you:

- **The app starts with no database at all.** The app's `DbContext` can stay on PostgreSQL or SQL Server with nothing listening: nothing in Warp connects at startup any more.
- **Or with EF Core in-memory**, if the tests use the context. Swap it in the same `ConfigureTestServices`, removing both registrations EF Core keeps for the provider:

  ```csharp
  services.RemoveAll<DbContextOptions<AppDbContext>>();
  services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>(); // Microsoft.EntityFrameworkCore.Infrastructure
  services.AddDbContext<AppDbContext>(x => x.UseInMemoryDatabase($"tests-{Guid.NewGuid():N}"));
  services.RemoveWarpHostedServices();
  ```

  Without the second `RemoveAll`, EF Core fails with "Services for database providers ... have been registered". Compute the database name once, outside the lambda, if several scopes of one test should see the same data: the lambda runs per scope.
- **Publishing works without anything else.** `IMediator` works as in production. Publishing stages `Job` rows on whatever context the app uses and saves them with it (on in-memory you can read them back with `context.Set<Job>()`), but nothing runs them: no worker, no message routing, no scheduling.
- **Warp's own services need a Warp provider on the test's database.** The dashboard's query and command services (`IJobQueryService`, `IJobCommandService` and the rest), the admin managers and Warp's background writers (call logs, metrics, seeders) run on Warp's own context, never on yours, and only a Warp provider that runs on your context's database opens it. On EF Core in-memory they throw at first use, with an error that names the providers and points here. A test that uses them runs on SQLite in memory, below.

### Or: let Warp start without the database

Instead of removing Warp's hosted services, a test can keep them and let them wait: set [`RequireDatabaseAtStartup = false`](configuration.md#starting-without-the-database). The host starts, Warp logs one Warning that it could not reach the database, and its server (registration, workers, server tasks, background services) waits in the background and retries quietly at Debug until the database is reachable, which in such a test is never. Stopping the host is clean.

The setting is code, on the app's own `AddWarp` / `AddWarpServer`, so let the test reach it through configuration:

```csharp
// Program.cs
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    opt.UsePostgreSql();
    opt.BindConfiguration(builder.Configuration.GetSection("Warp"));
});

// the test's factory
builder.UseSetting("Warp:RequireDatabaseAtStartup", "false");
```

Which to use:

- `RemoveWarpHostedServices()` takes Warp's background work out of the test entirely: nothing tries the database, and it also works when the context is EF Core in-memory (for publishing; Warp's own services need the SQLite setup above).
- `RequireDatabaseAtStartup = false` changes nothing in the app's registrations and also serves production (a service started before its database). It needs a relational provider: on an EF Core in-memory context the server cannot register at all, so use `RemoveWarpHostedServices()` there.

## Tests that use Warp's services: SQLite in memory

When a test reads or changes jobs through Warp's services (it lists jobs with `IJobQueryService`, requeues one with `IJobCommandService`, or reads what a background writer recorded), run the app's context on SQLite in memory and register Warp's SQLite provider. It needs the `Warp.Provider.Sqlite` package where `UseSqlite()` is called. Set it up once, in the test base:

```csharp
using Microsoft.Data.Sqlite;
using Warp.Provider.Sqlite;

public abstract class AppTestBase : IDisposable
{
    // One open connection for the whole host: an in-memory SQLite database lives as long as it does.
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    protected AppTestBase()
    {
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(x => x.UseSqlite(_connection));
        services.AddWarp<AppDbContext>(opt => opt.UseSqlite()); // the one line for Warp
        Services = services.BuildServiceProvider();

        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated(); // your tables and Warp's
    }

    protected ServiceProvider Services { get; }

    public void Dispose()
    {
        Services.Dispose();
        _connection.Dispose();
    }
}
```

Warp's own context uses that connection too, so it sees what your context saved and the other way round; the connection must live as long as the host (a field of the test base, or a singleton), not come from a scope. A named shared-cache database (`Data Source=tests;Mode=Memory;Cache=Shared`) works too, given as a connection string while one connection keeps it open; Warp's context then opens connections of its own to it. Warp never joins your test's transaction: while the test holds one open, Warp's reads and commands fail (on a shared-cache database with SQLite's "database table is locked"), so commit first. A connection string to a database only its own connection sees (`Data Source=:memory:` without `Cache=Shared`, or an empty `Data Source`) is refused with a message naming these two shapes: Warp's connection would open a new, empty database.

The Warp provider has to match the database the test runs on, and Warp's provider registrations are the first ones made. A `Program.cs` that calls `opt.UsePostgreSql()` keeps PostgreSQL for Warp even when a test swaps your context to SQLite, and Warp's services then fail with the provider error. Let the test choose, for example through configuration that `Program.cs` reads:

```csharp
// Program.cs
builder.Services.AddWarpServer<AppDbContext>(opt =>
{
    if (string.Equals(builder.Configuration["Warp:Provider"], "Sqlite", StringComparison.Ordinal))
    {
        opt.UseSqlite();
    }
    else
    {
        opt.UsePostgreSql();
    }
});
```

With `AddWarpServer` in `Program.cs`, also call `RemoveWarpHostedServices()` (above): a Warp server on SQLite needs a database file ([SQLite](sqlite.md)) and refuses to start on one in memory. Nothing executes jobs in this mode. Your context's interceptors, warnings configuration and retry strategy do not apply to Warp's reads and writes, as in production.

## Tests that need jobs to run: a real database

When the test is about what a job does once it runs (a handler's effect, a message's fan-out, retries, a mutex, a saga, a schedule), run the real server against a real database. Keep the app exactly as it is and point it at a container with [Testcontainers](https://dotnet.testcontainers.org/):

```csharp
using Testcontainers.PostgreSql;

public sealed class AppWithDatabaseFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:17").Build();

    public async ValueTask InitializeAsync() => await _postgres.StartAsync();

    public new async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", _postgres.GetConnectionString());
    }
}
```

Apply your migrations when the factory starts (they include Warp's tables) and reset the data between tests (for example with Respawn) rather than recreating the container. Jobs run on Warp's workers, asynchronously: wait for the effect you expect (poll the row, or the job's state through `IJobQueryService`) rather than sleeping.

## Startup checks on a non-relational context

Without `RemoveWarpHostedServices()`, Warp checks a few things when the host starts. The checks that read the database or its column types skip, with a `Debug` log, when your context runs on a provider they do not apply to (EF in-memory, or the other database): the storage-type check on Warp's columns, the PostgreSQL time-column and server-version checks, and the SQL Server compatibility-level check. The check that Warp's model is on your context is provider-agnostic and still runs.

Skipping the checks is not enough to run a server on EF in-memory: `AddWarpServer`'s workers and server tasks use transactions, bulk updates and provider SQL that only a relational database supports. Remove the hosted services, or use a real database. [`RequireDatabaseAtStartup = false`](configuration.md#starting-without-the-database) is about an unreachable database, not a non-relational one.
