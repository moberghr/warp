using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Warp.Core;
using Warp.Provider.Sqlite;
using Warp.Worker;

namespace Warp.Tests.Providers.Sqlite;

/// <summary>
/// The SQLite startup check as a host runs it: each setup the provider does not support refuses to start with its
/// own message, and an application that only publishes on an in-memory database (its tests) is left alone. Each test
/// gets a database file of its own in a temporary directory.
/// </summary>
[Trait("Category", "Sqlite")]
public sealed class SqliteDatabaseCheckServiceTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "warp-tests", $"check_{Guid.NewGuid():N}");

    private string File => Path.Combine(_directory, "app.db");

    private string FileConnectionString => $"Data Source={File}";

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearPool(new SqliteConnection(FileConnectionString));
        SqliteConnection.ClearPool(new SqliteConnection(FileConnectionString + ";Mode=ReadOnly"));
        Directory.Delete(_directory, recursive: true);

        return ValueTask.CompletedTask;
    }

    [TimedFact]
    public async Task StartAsync_ServerOnAnInMemoryDatabase_ThrowsAskingForAFile()
    {
        await using var provider = Build("Data Source=:memory:", server: true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("FILE database");
    }

    [TimedFact]
    public async Task StartAsync_PublisherOnAnInMemoryDatabase_StandsDown()
    {
        await using var provider = Build("Data Source=:memory:", server: false);

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    [TimedFact]
    public async Task StartAsync_DatabaseNotInWalMode_ThrowsNamingThePragma()
    {
        await CreateDatabaseAsync(walMode: false);
        await using var provider = Build(FileConnectionString, server: true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("PRAGMA journal_mode=WAL;");
    }

    [TimedFact]
    public async Task StartAsync_DatabaseFileMissing_ThrowsWithoutCreatingIt()
    {
        await using var provider = Build(FileConnectionString, server: true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("must exist");
        exception.Message.ShouldContain("apply the migrations");
        System.IO.File.Exists(File).ShouldBeFalse();
    }

    // The database opens, and its first statement fails CANTOPEN: in WAL mode it must create the -shm file beside it.
    [TimedFact]
    public async Task StartAsync_TheFileExistsButItsDirectoryRefusesNewFiles_NamesPermissionsWithoutAskingForMigrations()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && string.Equals(Environment.UserName, "root", StringComparison.Ordinal), "root creates files in a read-only directory");
        await CreateDatabaseAsync(walMode: true);
        SqliteConnection.ClearPool(new SqliteConnection(FileConnectionString));
        System.IO.File.Exists(File + "-shm").ShouldBeFalse("the last connection's close removes the -shm file");
        await using var provider = Build(FileConnectionString, server: true);
        using var denied = NewFilesDenied.In(_directory);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("could not open");
        exception.Message.ShouldContain("its directory");
        exception.Message.ShouldNotContain("migrations");
    }

    [TimedFact]
    public async Task StartAsync_ServerOnAReadOnlyConnectionString_ThrowsBeforeItsFirstWrite()
    {
        await CreateDatabaseAsync(walMode: true);
        await using var provider = Build(FileConnectionString + ";Mode=ReadOnly", server: true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("read-only");
    }

    // A publisher-only process (a reporting tool) may open the file read-only; it never writes Warp's rows.
    [TimedFact]
    public async Task StartAsync_PublisherOnAReadOnlyConnectionString_Starts()
    {
        await CreateDatabaseAsync(walMode: true);
        await using var provider = Build(FileConnectionString + ";Mode=ReadOnly", server: false);

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    [TimedFact]
    public async Task StartAsync_WalFileDatabaseWithWarpsDefaultSchema_Starts()
    {
        await CreateDatabaseAsync(walMode: true);
        await using var provider = Build(FileConnectionString, server: true);

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    [TimedFact]
    public async Task StartAsync_ApplicationContextOnAnotherProvider_StandsDown()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseInMemoryDatabase($"check-{Guid.NewGuid():N}"));
        services.AddWarp<TestContext>(x => x.UseSqlite());
        await using var provider = services.BuildServiceProvider();

        await Should.NotThrowAsync(() => Check(provider).StartAsync(Ct));
    }

    [TimedFact]
    public async Task StartAsync_TheFileIsNotADatabase_SaysSoWithoutAskingForMigrations()
    {
        await System.IO.File.WriteAllTextAsync(File, "this is a text file, not a SQLite database, and it is long enough to have a header to read", Ct);
        await using var provider = Build(FileConnectionString, server: true);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(provider).StartAsync(Ct));

        exception.Message.ShouldContain("is not a SQLite database");
        exception.Message.ShouldNotContain("migrations");
    }

    private static SqliteDatabaseCheckService<TestContext> Check(ServiceProvider provider) =>
        provider.GetServices<IHostedService>().OfType<SqliteDatabaseCheckService<TestContext>>().Single();

    // Warp's configuration as it comes, Schema "warp" included: SQLite ignores it.
    private static ServiceProvider Build(string connectionString, bool server)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(x => x.UseSqlite(connectionString));
        if (server)
        {
            services.AddWarpServer<TestContext>(x => x.UseSqlite());
        }
        else
        {
            services.AddWarp<TestContext>(x => x.UseSqlite());
        }

        return services.BuildServiceProvider();
    }

    // Takes away this process's right to create files in a directory until disposed: a deny rule for the current user
    // on Windows, mode 555 elsewhere.
    private sealed class NewFilesDenied : IDisposable
    {
        private readonly Action _restore;

        private NewFilesDenied(Action restore) => _restore = restore;

        public static NewFilesDenied In(string directory) => OperatingSystem.IsWindows() ? OnWindows(directory) : OnUnix(directory);

        public void Dispose() => _restore();

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static NewFilesDenied OnWindows(string directory)
        {
            var info = new DirectoryInfo(directory);
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);

            return new NewFilesDenied(() => RemoveRule(info, rule));
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static void RemoveRule(DirectoryInfo info, System.Security.AccessControl.FileSystemAccessRule rule)
        {
            var security = info.GetAccessControl();
            security.RemoveAccessRule(rule);
            info.SetAccessControl(security);
        }

        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private static NewFilesDenied OnUnix(string directory)
        {
            var mode = System.IO.File.GetUnixFileMode(directory);
            System.IO.File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            return new NewFilesDenied(() => Restore(directory, mode));
        }

        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private static void Restore(string directory, UnixFileMode mode) => System.IO.File.SetUnixFileMode(directory, mode);
    }

    // EnsureCreated puts a new database in WAL mode; the other mode is set by hand, as a database created some other
    // way would have it.
    private async Task CreateDatabaseAsync(bool walMode)
    {
        await using var context = new TestContext(new DbContextOptionsBuilder<TestContext>().UseSqlite(FileConnectionString).Options);
        await context.Database.EnsureCreatedAsync(Ct);
        if (!walMode)
        {
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=DELETE;", Ct);
        }
    }
}
