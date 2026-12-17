using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Warp.Core;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.PostgreSql;
using Warp.Provider.Sqlite;
using Warp.Provider.SqlServer;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;
using Warp.Tests.TestData.Handlers;

namespace Warp.Tests.Core;

/// <summary>
/// §5.12: an application that compiles its own context's model (<c>dotnet ef dbcontext optimize</c>, with
/// <c>AddWarp</c> registered at design time) starts and runs jobs. The compiled model is generated at test time by
/// EF's own generator and compiled outside Warp (<see cref="CompiledModelGenerator"/>): the generated converters
/// must compile against Warp's public API, <see cref="WarpModelGuard"/> must recognise them as Warp's, and a compiled
/// model that lacks part of Warp's runtime model (frozen before a configurator or a Warp upgrade) must refuse to
/// start. The design-time host is configured like <see cref="WarpTestServer"/>'s, snake_case on PostgreSQL.
/// </summary>
[GenerateDatabaseTests(SerializeInCollection = "HeavyIntegration")]
public abstract class CompiledHostModelTestsBase : IntegrationTestBase
{
    // One compiled model per provider per test process: scaffolding plus a Roslyn compile of ~45 files takes seconds.
    private static readonly ConcurrentDictionary<(string Provider, Type Context), Lazy<IModel>> Models = new();

    protected CompiledHostModelTestsBase(IDatabaseFixture fixture)
        : base(fixture)
    {
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // Generous budget (§4.4 opt-in): the first test per provider scaffolds and compiles the model.
    [TimedFact(60_000)]
    public async Task CompiledModel_HostStartsAndRunsAJob()
    {
        var model = CompiledModel<TestContext>();
        WarpCompiledModel.IsCompiled(model).ShouldBeTrue();

        await using var server = await WarpTestServer.StartAsync(
            Fixture,
            configure: null,
            configureServices: x => x.ConfigureDbContext<TestContext>(o => o.UseModel(model)));
        var publisher = server.CreatePublisher();
        var jobId = await publisher.Enqueue(new MetadataWriterRequest());
        await publisher.SaveChangesAsync(Ct);

        await server.WaitForJobState(jobId, State.Completed);

        // Read back through the application's compiled context: Warp's UTC converter runs on its compiled copy.
        await using var scope = server.GetService<IServiceScopeFactory>().CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestContext>();
        context.Model.ShouldBeSameAs(model);
        var job = await context.Set<Job>().AsNoTracking().SingleAsync(x => x.Id == jobId, Ct);
        job.CreateTime.Kind.ShouldBe(DateTimeKind.Utc);
        job.ExpireAt.ShouldNotBeNull().Kind.ShouldBe(DateTimeKind.Utc);
    }

    [TimedFact(60_000)]
    public async Task CompiledModel_MatchingWarpModel_PassesStartupValidation()
    {
        var model = CompiledModel<TestContext>();
        await using var services = BuildServices<TestContext>(model, configure: null);

        var validation = services.GetServices<IHostedService>().OfType<WarpModelValidationService<TestContext>>().Single();

        await Should.NotThrowAsync(() => validation.StartAsync(Ct));
    }

    // An entity configurator added after the model was generated: Warp's own contexts have the entity, the
    // application's frozen model does not, so the host would never write it. Refused at startup, naming it. The
    // configurator is a model input of Warp's contexts (WarpModelCacheKeyFactory), so this host's Warp context model
    // is its own and does not leak into other tests on TestContext.
    [TimedFact(60_000)]
    public async Task CompiledModel_MissingAConfiguratorEntity_RefusesToStart()
    {
        var model = CompiledModel<TestContext>();
        await using var services = BuildServices<TestContext>(
            model,
            x => x.EntityConfigurators.Add((builder, schema) => builder.Entity<CompiledModelLateRow>().ToTable("compiled_model_late_rows", schema)));

        var validation = services.GetServices<IHostedService>().OfType<WarpModelValidationService<TestContext>>().Single();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => validation.StartAsync(Ct));
        ex.Message.ShouldContain("compiled model");
        ex.Message.ShouldContain(nameof(CompiledModelLateRow));
    }

    // A publisher-only process (#516): no Warp provider, the application's context on the real database with its
    // compiled model. Startup never opens Warp's context (that would throw the provider error), so the comparison
    // against Warp's model is skipped: the configurator entity the compiled model lacks, refused above with a
    // provider, does not stop it here.
    [TimedFact(60_000)]
    public async Task CompiledModel_NoWarpProvider_StartsWithoutOpeningWarpsContext()
    {
        var model = CompiledModel<TestContext>();
        await using var services = BuildServices(
            model,
            (WarpBuilder<TestContext> x) => x.EntityConfigurators.Add((builder, schema) => builder.Entity<CompiledModelLateRow>().ToTable("compiled_model_late_rows", schema)),
            Provider(),
            ConnectionString(),
            warpProvider: "None");

        var validation = services.GetServices<IHostedService>().OfType<WarpModelValidationService<TestContext>>().Single();

        await Should.NotThrowAsync(() => validation.StartAsync(Ct));
        await using var scope = services.CreateAsyncScope();
        Should.Throw<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IWarpContext>())
            .Message.ShouldStartWith("No Warp provider is registered.");
    }

    // "PostgreSql", "Sqlite" or "SqlServer": the fixture's provider, which names the generated model's namespace too.
    private string Provider()
    {
        using var probe = Fixture.CreateContext();
        if (probe.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            return "PostgreSql";
        }

        return probe.Database.IsSqlite() ? "Sqlite" : "SqlServer";
    }

    private string ConnectionString()
    {
        using var probe = Fixture.CreateContext();

        return probe.Database.GetConnectionString()!;
    }

    private IModel CompiledModel<TContext>()
        where TContext : DbContext
    {
        var connectionString = ConnectionString();

        return Models.GetOrAdd((Provider(), typeof(TContext)), key => new Lazy<IModel>(() =>
        {
            // The design-time host: the application's context with AddWarp registered, as dotnet ef builds it.
            using var services = BuildServices<TContext>(model: null, configure: null, key.Provider, connectionString);
            using var scope = services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<TContext>();

            // An application's namespace, outside Warp.*: inside it, the generated `Worker` would bind to Warp.Worker.
            return CompiledModelGenerator.Generate(context, "CompiledModels." + key.Provider);
        })).Value;
    }

    private ServiceProvider BuildServices<TContext>(IModel? model, Action<WarpBuilder<TContext>>? configure)
        where TContext : DbContext
    {
        return BuildServices(model, configure, Provider(), ConnectionString());
    }

    // warpProvider: the Warp provider to register, "None" for none; by default the context's own.
    private static ServiceProvider BuildServices<TContext>(IModel? model, Action<WarpBuilder<TContext>>? configure, string provider, string connectionString, string? warpProvider = null)
        where TContext : DbContext
    {
        warpProvider ??= provider;
        var services = new ServiceCollection();
        services.AddLogging(x => x.SetMinimumLevel(LogLevel.Warning));
        services.AddDbContext<TContext>(x =>
        {
            if (string.Equals(provider, "PostgreSql", StringComparison.Ordinal))
            {
                x.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
            }
            else if (string.Equals(provider, "Sqlite", StringComparison.Ordinal))
            {
                x.UseSqlite(connectionString);
            }
            else
            {
                x.UseSqlServer(connectionString);
            }

            if (model is not null)
            {
                x.UseModel(model);
            }
        });
        services.AddWarp<TContext>(x =>
        {
            if (string.Equals(warpProvider, "PostgreSql", StringComparison.Ordinal))
            {
                x.UsePostgreSql();
            }
            else if (string.Equals(warpProvider, "Sqlite", StringComparison.Ordinal))
            {
                x.UseSqlite();
            }
            else if (string.Equals(warpProvider, "SqlServer", StringComparison.Ordinal))
            {
                x.UseSqlServer();
            }

            configure?.Invoke(x);
        });

        return services.BuildServiceProvider();
    }
}

public class CompiledModelLateRow
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}
