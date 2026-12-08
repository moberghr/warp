using System.Runtime.CompilerServices;
using Hangfire;
using Hangfire.PostgreSql;

namespace Warp.MemoryFootprint;

/// <summary>
/// Variants H (B + Hangfire server in the ASP.NET process) and HD (H + the Hangfire dashboard), for comparison
/// with D and E. Hangfire's defaults throughout: the configuration from its getting-started guide, PostgreSQL
/// storage with default <see cref="PostgreSqlStorageOptions"/>, <c>AddHangfireServer()</c> with default options.
/// Every Hangfire type is referenced only from here, in methods that are never inlined, so the other variants
/// never load Hangfire's assemblies (Program's top-level Main is compiled as one method).
/// </summary>
public static class HangfireVariant
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Register(IServiceCollection services, string connectionString)
    {
        services.AddHangfire(x => x
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(y => y.UseNpgsqlConnection(connectionString)));
        services.AddHangfireServer(x => MemorySnapshot.WorkerCount = x.WorkerCount);
    }

    // Creates Hangfire's schema (PrepareSchemaIfNecessary, on by default) during --migrate, as EnsureCreated
    // creates Warp's tables for D/E, so neither side pays schema creation inside the measured startup.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Migrate(IServiceProvider services)
    {
        using var connection = services.GetRequiredService<JobStorage>().GetConnection();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Enqueue(IServiceProvider services) =>
        services.GetRequiredService<IBackgroundJobClient>().Enqueue<HangfireNoopJob>(x => x.Run());

    // Jobs not finished yet: enqueued, processing or scheduled (a trivial job never fails or retries).
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Pending(IServiceProvider services)
    {
        var statistics = services.GetRequiredService<JobStorage>().GetMonitoringApi().GetStatistics();

        return statistics.Enqueued + statistics.Processing + statistics.Scheduled;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MapDashboard(WebApplication app) => app.MapHangfireDashboard();
}

/// <summary>The Hangfire counterpart of <see cref="NoopJob"/>: does nothing but mark the first job.</summary>
public sealed class HangfireNoopJob
{
    public void Run() => StartupTiming.Mark(ref StartupTiming.FirstJobMs);
}
