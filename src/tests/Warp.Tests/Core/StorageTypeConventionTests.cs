using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.CircuitBreaker;
using Warp.Core.Data.Converters;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Tests.Core;

// How Warp's own columns are stored is a contract: the provider claim SQL bakes literals of a fixed
// type in, and WarpContext mirrors column NAMES only — it never replays the consumer's
// ConfigureConventions — so a convention that retypes a Warp column diverges the two contexts and
// nothing executes. ApplyWarpModel pins enums, DateTime and Guid on its own entities for that
// reason; these are the rot guards, including the non-bleed guarantee for the consumer's own types.
// Model-build only, so every provider is asserted without a container (§4.2).
[Trait("Category", "NoDb")]
public class StorageTypeConventionTests
{
    private const string PostgresConnection = "Host=dummy;Database=warp";
    private const string SqlServerConnection = "Server=dummy;Database=warp";
    private const string SqliteConnection = "Data Source=dummy.db";

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpEnumProperties_AreStoredAsInteger_WhenNoConventionApplied(string provider)
    {
        // TestContext takes an optional schema argument, so it is built directly rather than through
        // the shared Activator helper.
        var builder = new DbContextOptionsBuilder<TestContext>();
        Provider(builder, provider).UseSnakeCaseNamingConvention();
        using var context = new TestContext(builder.Options);

        WarpProperties(context.Model)
            .Where(x => IsEnum(x.Property))
            .Where(x => x.Property.GetProviderClrType() != typeof(int))
            .Select(x => x.Describe())
            .ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpEnumProperties_AreStoredAsInteger_WhenConsumerRetypesWarpColumns(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);

        WarpProperties(context.Model)
            .Where(x => IsEnum(x.Property))
            .Where(x => x.Property.GetProviderClrType() != typeof(int))
            .Select(x => x.Describe())
            .ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpEnumProperty_IsStoredAsInteger_WhenTheEntityDeclaresNoExplicitPin(string provider)
    {
        using var context = Context<UnpinnedWarpEntityContext>(provider);

        // Every Warp entity currently pins its enums explicitly at the declaration, so the tests above
        // pass on those pins alone and cannot see the sweep. This context registers a Warp entity type
        // WITHOUT Warp's own configuration — the case the sweep exists to backstop, i.e. a new entity
        // whose author forgot the explicit pin — so it fails if the enum arm of the sweep is removed.
        var state = context.Model.FindEntityType(typeof(CircuitBreakerState))!
            .FindProperty(nameof(CircuitBreakerState.State))!;

        state.GetProviderClrType().ShouldBe(typeof(int));
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpDateTimeProperties_KeepUtcConversion_WhenConsumerRetypesWarpColumns(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);

        // The UTC converter round-trips DateTime to DateTime (§5.7): a provider type of anything else
        // means the consumer's conversion reached Warp's column and took the Kind stamp with it.
        WarpProperties(context.Model)
            .Where(x => Unwrap(x.Property) == typeof(DateTime))
            .Where(x => UnwrapType(x.Property.GetValueConverter()?.ProviderClrType) != typeof(DateTime))
            .Select(x => x.Describe())
            .ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpGuidProperties_KeepNativeType_WhenConsumerRetypesWarpColumns(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);

        WarpProperties(context.Model)
            .Where(x => Unwrap(x.Property) == typeof(Guid))
            .Where(x => x.Property.GetProviderClrType() is not null)
            .Select(x => x.Describe())
            .ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void ConsumerProperties_KeepTheirConventionTypes_WhenWarpPinsItsOwn(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);
        var consumer = context.Model.FindEntityType(typeof(ConsumerRow))!;

        // Warp pinning its own storage must not reach across into the consumer's entities —
        // conversions and facets both keep applying there.
        consumer.FindProperty(nameof(ConsumerRow.Flavour))!.GetProviderClrType().ShouldBe(typeof(string));
        consumer.FindProperty(nameof(ConsumerRow.PlacedAt))!.GetValueConverter().ShouldBeOfType<TicksDateTimeConverter>();
        consumer.FindProperty(nameof(ConsumerRow.PlacedAt))!.GetValueComparer().ShouldBeOfType<CoarseDateTimeComparer>();
        consumer.FindProperty(nameof(ConsumerRow.Reference))!.GetProviderClrType().ShouldBe(typeof(string));
        consumer.FindProperty(nameof(ConsumerRow.Note))!.GetMaxLength().ShouldBe(50);
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpScalarProperties_KeepNativeTypes_WhenConsumerRetypesWarpColumns(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);

        // The generalized reclaim: every non-whitelisted scalar goes back to native storage, so bool,
        // int, long and double conversions never reach Warp's columns either.
        WarpProperties(context.Model)
            .Where(x => !IsEnum(x.Property))
            .Where(x => Unwrap(x.Property) != typeof(DateTime))
            .Where(x => Unwrap(x.Property) != typeof(IReadOnlyList<TimeSpan>))
            .Where(x => x.Property.GetProviderClrType() is not null || x.Property.GetValueConverter() is not null)
            .Select(x => x.Describe())
            .ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpStringProperties_KeepWarpFacets_WhenConsumerAppliesFacetConventions(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);
        var job = context.Model.FindEntityType(typeof(Job))!;

        // Pre-convention facets land at property creation with the same configuration source as
        // Warp's own fluent calls, so ApplyWarpModel resets and re-declares: Warp's declared facets
        // survive, the consumer's model-wide ones do not — a global HaveMaxLength must never
        // silently truncate Job.Message, and a global HaveColumnType must never retype it.
        job.FindProperty(nameof(Job.Message))!.GetMaxLength().ShouldBeNull();
        job.FindProperty(nameof(Job.Message))!.FindAnnotation("Relational:ColumnType").ShouldBeNull();
        job.FindProperty(nameof(Job.Message))!.IsUnicode().ShouldBeNull();
        job.FindProperty(nameof(Job.Application))!.GetMaxLength().ShouldBe(200);
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void RetryScheduleConverter_SurvivesTheReclaim(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);
        var delivery = context.Model.FindEntityType(typeof(Warp.Core.Data.Entities.WebhookDelivery))!;

        // The reclaim wipes converters and the re-declaration restores Warp's own — losing this one
        // would silently break webhook retry-schedule persistence (§8.20 roundtrip mandate).
        delivery.FindProperty(nameof(Warp.Core.Data.Entities.WebhookDelivery.RetrySchedule))!
            .GetValueConverter()
            .ShouldNotBeNull();
    }

    [TimedFact]
    public void EnsureWarpStorageContract_Throws_WhenAFinalizingConventionRetypesAWarpColumn()
    {
        var options = new DbContextOptionsBuilder<FinalizingConventionContext>()
            .UseNpgsql(PostgresConnection)
            .Options;

        using var context = new FinalizingConventionContext(options);

        // A convention added via ConfigureConventions(c => c.Conventions.Add(...)) runs at model
        // finalization — after OnModelCreating and past every build-time pin. The boot guard is the
        // only line of defense, and it must name the property.
        var ex = Should.Throw<InvalidOperationException>(() => WarpModelGuard.EnsureWarpStorageContract(context));

        ex.Message.ShouldContain("Job.Kind");
    }

    [TimedFact]
    public void ExplicitFacetOverride_AfterApplyWarpModel_StillWins()
    {
        var options = new DbContextOptionsBuilder<EscapeHatchContext>()
            .UseNpgsql(PostgresConnection)
            .Options;

        using var context = new EscapeHatchContext(options);

        // The documented escape hatch: a deliberate per-property FACET override placed after
        // ApplyWarpModel in the consumer's OnModelCreating outranks the ownership pass, which only
        // neutralizes model-wide conventions. Conversions are not part of the hatch — the boot
        // guard rejects those.
        context.Model.FindEntityType(typeof(Job))!
            .FindProperty(nameof(Job.Message))!
            .GetMaxLength()
            .ShouldBe(123);
    }

    [TimedFact]
    public void EnsureWarpStorageContract_Throws_WhenAForeignDateTimeConverterIsPlacedOnAWarpColumn()
    {
        var options = new DbContextOptionsBuilder<ForeignDateTimeConverterContext>()
            .UseNpgsql(PostgresConnection)
            .Options;

        using var context = new ForeignDateTimeConverterContext(options);

        // A DateTime-to-DateTime converter has the right CLR shape but can carry local-time
        // semantics — the guard accepts Warp's own UTC converters (or an EF compiled model's copy of
        // them, same type and expressions), nothing else.
        var ex = Should.Throw<InvalidOperationException>(() => WarpModelGuard.EnsureWarpStorageContract(context));

        ex.Message.ShouldContain("Job.CreateTime");
    }

    [TimedFact]
    public void EnsureWarpStorageContract_Throws_WhenARetryScheduleConverterIsReplaced()
    {
        var options = new DbContextOptionsBuilder<ForeignRetryScheduleConverterContext>()
            .UseNpgsql(PostgresConnection)
            .Options;

        using var context = new ForeignRetryScheduleConverterContext(options);

        var ex = Should.Throw<InvalidOperationException>(() => WarpModelGuard.EnsureWarpStorageContract(context));

        ex.Message.ShouldContain("WebhookDelivery.RetrySchedule");
    }

    // An EF compiled model holds NEW converter instances whose lambdas are Warp's, written out as code. The copies
    // here are written out the same way (fresh expression trees from this assembly's source), so they must pass.
    [TimedFact]
    public void EnsureWarpStorageContract_Accepts_ACompiledCopyOfWarpsConverters()
    {
        var options = new DbContextOptionsBuilder<ConverterCopyContext>()
            .UseNpgsql(PostgresConnection)
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new ConverterCopyContext(options, ConverterCopyContext.Copy.Exact);

        Should.NotThrow(() => WarpModelGuard.EnsureWarpStorageContract(context));
    }

    // One token away from Warp's nullable UTC converter (the read stamps Local, not Utc): another conversion.
    [TimedFact]
    public void EnsureWarpStorageContract_Throws_WhenACopyDiffersInItsBody()
    {
        var options = new DbContextOptionsBuilder<ConverterCopyContext>()
            .UseNpgsql(PostgresConnection)
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new ConverterCopyContext(options, ConverterCopyContext.Copy.LocalKindOnRead);

        var ex = Should.Throw<InvalidOperationException>(() => WarpModelGuard.EnsureWarpStorageContract(context));

        ex.Message.ShouldContain("Job.ExpireAt");
        ex.Message.ShouldNotContain("Job.CreateTime");
    }

    // Warp's expressions, but a subclass: it can override the conversion, so the type must be Warp's exactly.
    [TimedFact]
    public void EnsureWarpStorageContract_Throws_WhenACopyIsASubclass()
    {
        var options = new DbContextOptionsBuilder<ConverterCopyContext>()
            .UseNpgsql(PostgresConnection)
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using var context = new ConverterCopyContext(options, ConverterCopyContext.Copy.Subclass);

        var ex = Should.Throw<InvalidOperationException>(() => WarpModelGuard.EnsureWarpStorageContract(context));

        ex.Message.ShouldContain("Job.CreateTime");
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void IsCompiled_RuntimeBuiltModel_IsFalse(string provider)
    {
        var builder = new DbContextOptionsBuilder<TestContext>();
        Provider(builder, provider);
        using var context = new TestContext(builder.Options);

        WarpCompiledModel.IsCompiled(context.Model).ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WarpDateTimeProperties_DoNotKeepConsumerComparers(string provider)
    {
        using var context = Context<HostileConventionContext>(provider);

        // A comparer welded on by Properties<T>().HaveConversion<TConv, TComparer>() would make
        // Warp's change tracking skip small updates (a requeue ScheduleTime reset, a heartbeat
        // bump) — the reclaim strips comparers along with converters.
        var comparer = context.Model.FindEntityType(typeof(Job))!
            .FindProperty(nameof(Job.CreateTime))!
            .GetValueComparer();

        comparer.ShouldNotBeOfType<CoarseDateTimeComparer>();
    }

    [TimedFact]
    public void ConfiguratorAddedDateTimeProperty_OnAWarpEntity_GetsPinnedAndPassesTheContract()
    {
        // A dedicated TContext: EF caches the built model per closed context type, so reusing
        // WarpContext<HostileConventionContext> here would silently get the model an earlier
        // test built WITHOUT the configurator.
        var services = new ServiceCollection();
        var configuration = new WarpConfiguration();
        configuration.EntityConfigurators.Add((modelBuilder, _) =>
            modelBuilder.Entity<Job>().Property<DateTime>("AddonAuditedAt"));
        services.AddDbContext<WarpContext<ConfiguratorHostContext>>((sp, x) => x
            .UseNpgsql(PostgresConnection)
            .UseWarpServerModel(configuration, sp.GetRequiredService<IWarpServerModelNames>()));
        services.AddDbContext<ConfiguratorHostContext>(x => x.UseNpgsql(PostgresConnection));
        services.AddSingleton<IWarpServerModelNames>(sp =>
            new WarpServerModelNames<ConfiguratorHostContext>(sp.GetRequiredService<IServiceScopeFactory>()));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var server = scope.ServiceProvider.GetRequiredService<WarpContext<ConfiguratorHostContext>>();

        // A configurator-added property lands after ApplyWarpModel's ownership pass; the re-pin
        // gives it Warp's UTC converter so the storage contract stays satisfiable for addons.
        var added = server.Model.FindEntityType(typeof(Job))!.FindProperty("AddonAuditedAt")!;
        added.GetValueConverter().ShouldNotBeNull();
        Should.NotThrow(() => WarpModelGuard.EnsureWarpStorageContract(server));
    }

    [TimedFact]
    public void EnsureWarpStorageContract_Passes_OnACleanModel()
    {
        using var context = Context<HostileConventionContext>(provider: "PostgreSql");

        Should.NotThrow(() => WarpModelGuard.EnsureWarpStorageContract(context));
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void ServerContext_MatchesUserContextColumnTypes_WhenConsumerRetypesWarpColumns(string provider)
    {
        var services = new ServiceCollection();
        services.AddDbContext<HostileConventionContext>(x => Provider(x, provider).UseSnakeCaseNamingConvention());
        services.AddDbContext<WarpContext<HostileConventionContext>>((sp, x) => Provider(x, provider)
            .UseWarpServerModel(new WarpConfiguration(), sp.GetRequiredService<IWarpServerModelNames>()));
        services.AddSingleton<IWarpServerModelNames>(sp =>
            new WarpServerModelNames<HostileConventionContext>(sp.GetRequiredService<IServiceScopeFactory>()));

        using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = serviceProvider.CreateScope();
        var userModel = scope.ServiceProvider.GetRequiredService<HostileConventionContext>().Model;
        var serverModel = scope.ServiceProvider.GetRequiredService<WarpContext<HostileConventionContext>>().Model;

        // Both contexts read and write the same physical columns, so any disagreement here is the
        // "operator does not exist" failure the server tasks hit every tick.
        var divergent = WarpProperties(serverModel)
            .Select(x =>
                new
                {
                    x.Entity,
                    x.Property,
                    UserType = userModel.FindEntityType(x.Entity.ClrType)
                        ?.FindProperty(x.Property.Name)
                        ?.GetColumnType() ?? "absent from the user model",
                })
            .Where(x => !string.Equals(x.Property.GetColumnType(), x.UserType, StringComparison.Ordinal))
            .Select(x => $"{x.Entity.ClrType.Name}.{x.Property.Name}: server={x.Property.GetColumnType()} user={x.UserType}");

        divergent.ShouldBeEmpty();
    }

    [TimedTheory]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void WebhookEndpointHealthColumns_AreUnderTheStorageContract_WhenConsumerRetypesWarpColumns(string provider)
    {
        // 8.1 columns pinned by name, under the hostile conventions: the sweeps above cover them generically, this
        // fails loudly if one of them ever falls outside the Warp model (a new entity left out of ApplyWarpModel).
        using var context = Context<HostileConventionContext>(provider);
        var delivery = context.Model.FindEntityType(typeof(Warp.Core.Data.Entities.WebhookDelivery))!;
        var endpoint = context.Model.FindEntityType(typeof(Warp.Core.Data.Entities.WebhookEndpoint)).ShouldNotBeNull();

        UnwrapType(delivery.FindProperty(nameof(Warp.Core.Data.Entities.WebhookDelivery.LastFailureReason))!.GetProviderClrType()).ShouldBe(typeof(int));
        endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.State))!.GetProviderClrType().ShouldBe(typeof(int));
        delivery.FindProperty(nameof(Warp.Core.Data.Entities.WebhookDelivery.LastStatusCode))!.GetProviderClrType().ShouldBeNull();
        delivery.FindProperty(nameof(Warp.Core.Data.Entities.WebhookDelivery.DedupeKey))!.GetMaxLength().ShouldBe(64);
        endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.Name))!.GetMaxLength().ShouldBe(200);
        delivery.GetIndexes().ShouldContain(x => x.IsUnique && x.Properties.Count == 1 && x.Properties[0].Name == nameof(Warp.Core.Data.Entities.WebhookDelivery.DedupeKey));

        var times = new[]
        {
            delivery.FindProperty(nameof(Warp.Core.Data.Entities.WebhookDelivery.LastAttemptAt))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.FailingSince))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.LastSuccessAt))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.LastFailureAt))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.NextProbeAt))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.StillFailingNotifiedAt))!,
            endpoint.FindProperty(nameof(Warp.Core.Data.Entities.WebhookEndpoint.CreatedAt))!,
        };

        times.ShouldAllBe(x => UnwrapType(x.GetValueConverter()!.ProviderClrType) == typeof(DateTime));

        // The stale-bucket sweep's index, in the same 8.1 migration.
        context.Model.FindEntityType(typeof(RateLimitBucket))!.GetIndexes()
            .ShouldContain(x => x.Properties.Count == 1 && x.Properties[0].Name == nameof(RateLimitBucket.UpdatedAt));
    }

    private static DbContextOptionsBuilder Provider(DbContextOptionsBuilder builder, string provider)
    {
        if (string.Equals(provider, "SqlServer", StringComparison.Ordinal))
        {
            return builder.UseSqlServer(SqlServerConnection);
        }

        // Not cached: this NoDb process is at EF's twenty cached internal service providers, and SQLite would add a
        // shape of its own. An uncached build still raises EF's warning once twenty are cached, so it is ignored here
        // (as at every uncached build in this class); otherwise the test order decides whether it throws.
        return string.Equals(provider, "Sqlite", StringComparison.Ordinal)
            ? builder.UseSqlite(SqliteConnection)
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            : builder.UseNpgsql(PostgresConnection);
    }

    private static TContext Context<TContext>(string provider)
        where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>();
        Provider(builder, provider).UseSnakeCaseNamingConvention();

        return (TContext)Activator.CreateInstance(typeof(TContext), builder.Options)!;
    }

    private static IEnumerable<WarpProperty> WarpProperties(IReadOnlyModel model)
    {
        return model.GetEntityTypes()
            .Where(x => x.ClrType.Assembly == typeof(Job).Assembly)
            .SelectMany(x => x.GetProperties()
                .Select(y =>
                    new WarpProperty(x, y)));
    }

    private static Type Unwrap(IReadOnlyProperty property)
    {
        return UnwrapType(property.ClrType)!;
    }

    // A nullable DateTime keeps its nullability through the converter, so the provider type of
    // UtcNullableDateTime is DateTime? — unwrap before comparing.
    private static Type? UnwrapType(Type? type)
    {
        return type is null ? null : Nullable.GetUnderlyingType(type) ?? type;
    }

    private static bool IsEnum(IReadOnlyProperty property)
    {
        return Unwrap(property).IsEnum;
    }

    private sealed record WarpProperty(IReadOnlyEntityType Entity, IReadOnlyProperty Property)
    {
        public string Describe()
        {
            var provider = Property.GetProviderClrType()?.Name ?? "native";

            return $"{Entity.ClrType.Name}.{Property.Name} store={Property.GetColumnType()} providerClr={provider}";
        }
    }
}

// A consuming context that retypes all three families Warp cares about, model-wide.
internal class HostileConventionContext : DbContext
{
    public HostileConventionContext(DbContextOptions<HostileConventionContext> options)
        : base(options)
    {
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Enum>().HaveConversion<string>();
        configurationBuilder.Properties<DateTime>().HaveConversion<TicksDateTimeConverter, CoarseDateTimeComparer>();
        configurationBuilder.Properties<Guid>().HaveConversion<string>();
        configurationBuilder.Properties<bool>().HaveConversion<string>();
        configurationBuilder.Properties<int>().HaveConversion<string>();
        configurationBuilder.Properties<long>().HaveConversion<string>();
        configurationBuilder.Properties<double>().HaveConversion<decimal>();
        configurationBuilder.Properties<string>().HaveMaxLength(50).AreUnicode(false);
        configurationBuilder.Properties<string>().HaveColumnType("varchar(64)");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<ConsumerRow>();
        modelBuilder.ApplyWarpModel("warp");
    }
}

// A Warp entity type registered WITHOUT Warp's own configuration, so nothing pins its enum but the
// sweep — standing in for a future Warp entity whose author forgets the explicit pin.
internal class UnpinnedWarpEntityContext : DbContext
{
    public UnpinnedWarpEntityContext(DbContextOptions<UnpinnedWarpEntityContext> options)
        : base(options)
    {
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Enum>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<CircuitBreakerState>().HasKey(x => x.GroupKey);
        modelBuilder.PinWarpStorageTypes();
    }
}

internal sealed class CoarseDateTimeComparer : Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<DateTime>
{
    public CoarseDateTimeComparer()
        : base((x, y) => x.Date == y.Date, x => x.Date.GetHashCode())
    {
    }
}

internal sealed class TicksDateTimeConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>
{
    public TicksDateTimeConverter()
        : base(x => x.ToLocalTime(), x => x)
    {
    }
}

internal class ConfiguratorHostContext : DbContext
{
    public ConfiguratorHostContext(DbContextOptions<ConfiguratorHostContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");
    }
}

internal class ForeignDateTimeConverterContext : DbContext
{
    public ForeignDateTimeConverterContext(DbContextOptions<ForeignDateTimeConverterContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");
        modelBuilder.Entity<Job>().Property(x => x.CreateTime).HasConversion(new TicksDateTimeConverter());
    }
}

internal class ForeignRetryScheduleConverterContext : DbContext
{
    public ForeignRetryScheduleConverterContext(DbContextOptions<ForeignRetryScheduleConverterContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");
        modelBuilder.Entity<Warp.Core.Data.Entities.WebhookDelivery>()
            .Property(x => x.RetrySchedule)
            .HasConversion(
                x => string.Join(";", x.Select(y => y.TotalSeconds)),
                x => x.Split(";", StringSplitOptions.RemoveEmptyEntries).Select(y => TimeSpan.FromSeconds(double.Parse(y, System.Globalization.CultureInfo.InvariantCulture))).ToList());
    }
}

// Puts copies of Warp's converters on Warp's columns after ApplyWarpModel, the way an EF compiled model holds them.
// Its options turn EF's service-provider caching off: each copy shape then gets its own model (EF caches models per
// internal provider, keyed by context type), and the NoDb suite's count of cached providers, which EF caps at 20, is
// not raised.
internal class ConverterCopyContext : DbContext
{
    private readonly Copy _copy;

    public ConverterCopyContext(DbContextOptions<ConverterCopyContext> options, Copy copy)
        : base(options)
    {
        _copy = copy;
    }

    public enum Copy
    {
        Exact = 1,
        LocalKindOnRead = 2,
        Subclass = 3,
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");

        var job = modelBuilder.Entity<Job>();
        job.Property(x => x.CreateTime).HasConversion(_copy == Copy.Subclass
            ? new UtcSubclassConverter()
            : new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
        job.Property(x => x.ExpireAt).HasConversion(_copy == Copy.LocalKindOnRead
            ? new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                v => v.HasValue ? WarpStorageConversions.ToUtc(v.Value) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Local) : v)
            : new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                v => v.HasValue ? WarpStorageConversions.ToUtc(v.Value) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v));
        modelBuilder.Entity<Warp.Core.Data.Entities.WebhookDelivery>()
            .Property(x => x.RetrySchedule)
            .HasConversion(
                new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<IReadOnlyList<TimeSpan>, string>(
                    v => WarpStorageConversions.SerializeRetrySchedule(v),
                    v => WarpStorageConversions.DeserializeRetrySchedule(v)));
    }

    private sealed class UtcSubclassConverter : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>
    {
        public UtcSubclassConverter()
            : base(v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
        {
        }
    }
}

internal class EscapeHatchContext : DbContext
{
    public EscapeHatchContext(DbContextOptions<EscapeHatchContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");
        modelBuilder.Entity<Job>().Property(x => x.Message).HasMaxLength(123);
    }
}

// The one surface build-time ordering cannot beat: a runtime convention added by the host runs at
// model finalization, after OnModelCreating entirely. WarpModelGuard.EnsureWarpStorageContract is
// the guard for it.
internal class FinalizingConventionContext : DbContext
{
    public FinalizingConventionContext(DbContextOptions<FinalizingConventionContext> options)
        : base(options)
    {
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Conventions.Add(_ => new RetypeWarpColumnConvention());
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyWarpModel("warp");
    }

    private sealed class RetypeWarpColumnConvention : IModelFinalizingConvention
    {
        public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
        {
            modelBuilder.Metadata.FindEntityType(typeof(Job))
                ?.FindProperty(nameof(Job.Kind))
                ?.SetProviderClrType(typeof(string), fromDataAnnotation: false);
        }
    }
}

internal class ConsumerRow
{
    public int Id { get; set; }

    public State Flavour { get; set; }

    public DateTime PlacedAt { get; set; }

    public Guid Reference { get; set; }

    public string Note { get; set; } = string.Empty;
}
