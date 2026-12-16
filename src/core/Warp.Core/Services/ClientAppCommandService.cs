using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Warp.Core.ClientObservability;
using Warp.Core.Data.Entities;
using Warp.Core.Events;
using Warp.Core.Metrics;
using Warp.Core.Models;
using Warp.Core.Notifications;

namespace Warp.Core.Services;

/// <summary>
/// Creates and changes the frontend applications and ingest keys managed in the dashboard (§8.27). Registered by
/// <c>AddWarp</c>, so any dashboard host resolves it. <c>author</c> is the acting dashboard user. Every change wakes the
/// ingest endpoint of this process, and of others with <c>UseDatabasePush()</c>; without it they apply it at their next
/// <c>KeyRefreshInterval</c>.
/// </summary>
public interface IClientAppCommandService
{
    /// <summary>Creates an application with its first, enabled key. Returns the application's id.</summary>
    Task<ClientAppWriteResult> Create(string? name, IReadOnlyList<string>? allowedOrigins, string? ingestUrl, string author, CancellationToken ct);

    /// <summary>Replaces an application's origins and ingest URL.</summary>
    Task<ClientAppWriteResult> UpdateSettings(int id, IReadOnlyList<string>? allowedOrigins, string? ingestUrl, string author, CancellationToken ct);

    /// <summary>Deletes an application and all its keys. The events stored under its name stay.</summary>
    Task<ClientAppWriteResult> Delete(int id, string author, CancellationToken ct);

    /// <summary>Adds an enabled key to an application. Returns the key's id.</summary>
    Task<ClientAppWriteResult> CreateKey(int appId, string? label, string author, CancellationToken ct);

    /// <summary>Enables or disables a key. One already in that state is left as it is.</summary>
    Task<ClientAppWriteResult> SetKeyEnabled(int keyId, bool isEnabled, string author, CancellationToken ct);

    Task<ClientAppWriteResult> DeleteKey(int keyId, string author, CancellationToken ct);
}

/// <summary>
/// <see cref="IClientAppCommandService"/>: low-contention admin writes, each one <c>SaveChanges</c> and an audit line that
/// names the acting user and at most the start of a key.
/// </summary>
public sealed class ClientAppCommandService<TContext> : IClientAppCommandService
    where TContext : DbContext
{
    private readonly DbContext _context;
    private readonly TimeProvider _timeProvider;
    private readonly ServerTaskSignals<TContext> _signals;
    private readonly IWarpNotificationTransport _transport;
    private readonly ILogger<ClientAppCommandService<TContext>> _logger;

    public ClientAppCommandService(
        TContext context,
        TimeProvider timeProvider,
        ServerTaskSignals<TContext> signals,
        IWarpNotificationTransport transport,
        ILogger<ClientAppCommandService<TContext>> logger)
        : this((DbContext)context, timeProvider, signals, transport, logger)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal ClientAppCommandService(
        DbContext context,
        TimeProvider timeProvider,
        ServerTaskSignals<TContext> signals,
        IWarpNotificationTransport transport,
        ILogger<ClientAppCommandService<TContext>> logger)
    {
        _context = context;
        _timeProvider = timeProvider;
        _signals = signals;
        _transport = transport;
        _logger = logger;
    }

    public async Task<ClientAppWriteResult> Create(string? name, IReadOnlyList<string>? allowedOrigins, string? ingestUrl, string author, CancellationToken ct)
    {
        if (!ClientAppValidation.TryNormalizeName(name, out var appName, out var error)
            || !ClientAppValidation.TryNormalizeOrigins(allowedOrigins, out var origins, out error)
            || !ClientAppValidation.TryNormalizeIngestUrl(ingestUrl, out var url, out error))
        {
            return Invalid(error);
        }

        // In memory, because collations disagree on case (the metric boards' rule); the unique index settles a race.
        var names = await NamesAsync(ct);
        if (names.Contains(appName, StringComparer.OrdinalIgnoreCase))
        {
            return NameTaken(appName);
        }

        if (names.Count >= ClientAppValidation.MaxApps)
        {
            return Invalid($"There are already {ClientAppValidation.MaxApps} frontend applications.");
        }

        var actor = MetricAnnotationValidation.NormalizeAuthor(author);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var app = new ClientApp
        {
            Name = appName,
            AllowedOrigins = ClientAppValidation.JoinOrigins(origins),
            IngestUrl = url,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
        };

        // Two saves in one transaction: the key needs the id the first one generates.
        await using (var transaction = await _context.Database.BeginTransactionAsync(ct))
        {
            _context.Set<ClientApp>().Add(app);
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync(ct);
                _context.ChangeTracker.Clear();
                if ((await NamesAsync(ct)).Contains(appName, StringComparer.OrdinalIgnoreCase))
                {
                    return NameTaken(appName);
                }

                throw;
            }

            var key = NewKey(app.Id, label: null, actor, now);
            _context.Set<ClientAppKey>().Add(key);
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation("Frontend application '{Application}' created by {Author} with ingest key {KeyPrefix}…", appName, actor, ClientAppValidation.LoggedKey(key.Key));
        }

        await AnnounceAsync();

        return Done(app.Id);
    }

    public async Task<ClientAppWriteResult> UpdateSettings(int id, IReadOnlyList<string>? allowedOrigins, string? ingestUrl, string author, CancellationToken ct)
    {
        if (!ClientAppValidation.TryNormalizeOrigins(allowedOrigins, out var origins, out var error)
            || !ClientAppValidation.TryNormalizeIngestUrl(ingestUrl, out var url, out error))
        {
            return Invalid(error);
        }

        var app = await FindAppAsync(id, ct);
        if (app is null)
        {
            return AppNotFound();
        }

        app.AllowedOrigins = ClientAppValidation.JoinOrigins(origins);
        app.IngestUrl = url;
        app.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        if (!await TrySaveAsync(ct))
        {
            return AppNotFound();
        }

        _logger.LogInformation("Frontend application '{Application}' settings changed by {Author}", app.Name, MetricAnnotationValidation.NormalizeAuthor(author));
        await AnnounceAsync();

        return Done(app.Id);
    }

    public async Task<ClientAppWriteResult> Delete(int id, string author, CancellationToken ct)
    {
        var app = await FindAppAsync(id, ct);
        if (app is null)
        {
            return AppNotFound();
        }

        // The keys go with it by the foreign key's cascade.
        _context.Set<ClientApp>().Remove(app);
        if (!await TrySaveAsync(ct))
        {
            return AppNotFound();
        }

        _logger.LogInformation("Frontend application '{Application}' and its ingest keys deleted by {Author}", app.Name, MetricAnnotationValidation.NormalizeAuthor(author));
        await AnnounceAsync();

        return Done(id);
    }

    public async Task<ClientAppWriteResult> CreateKey(int appId, string? label, string author, CancellationToken ct)
    {
        if (!ClientAppValidation.TryNormalizeLabel(label, out var keyLabel, out var error))
        {
            return Invalid(error);
        }

        var name = await AppNameAsync(appId, ct);
        if (name is null)
        {
            return AppNotFound();
        }

        var count = await _context.Set<ClientAppKey>()
            .Where(x => x.ClientAppId == appId)
            .CountAsync(ct);
        if (count >= ClientAppValidation.MaxKeysPerApp)
        {
            return Invalid($"The application already has {ClientAppValidation.MaxKeysPerApp} keys. Delete one that is no longer used.");
        }

        var actor = MetricAnnotationValidation.NormalizeAuthor(author);
        var key = NewKey(appId, keyLabel, actor, _timeProvider.GetUtcNow().UtcDateTime);
        _context.Set<ClientAppKey>().Add(key);
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            if (await AppNameAsync(appId, ct) is null)
            {
                return AppNotFound();
            }

            throw;
        }

        _logger.LogInformation("Ingest key {KeyPrefix}… of frontend application '{Application}' created by {Author}", ClientAppValidation.LoggedKey(key.Key), name, actor);
        await AnnounceAsync();

        return Done(key.Id);
    }

    public async Task<ClientAppWriteResult> SetKeyEnabled(int keyId, bool isEnabled, string author, CancellationToken ct)
    {
        var key = await FindKeyAsync(keyId, ct);
        if (key is null)
        {
            return KeyNotFound();
        }

        if (isEnabled == key.DisabledAt is null)
        {
            return Done(key.Id);
        }

        var name = await AppNameAsync(key.ClientAppId, ct);
        var actor = MetricAnnotationValidation.NormalizeAuthor(author);
        key.DisabledAt = isEnabled ? null : _timeProvider.GetUtcNow().UtcDateTime;
        key.DisabledBy = isEnabled ? null : actor;
        if (!await TrySaveAsync(ct))
        {
            return KeyNotFound();
        }

        _logger.LogInformation(
            "Ingest key {KeyPrefix}… of frontend application '{Application}' {Action} by {Author}",
            ClientAppValidation.LoggedKey(key.Key),
            name,
            isEnabled ? "enabled" : "disabled",
            actor);
        await AnnounceAsync();

        return Done(key.Id);
    }

    public async Task<ClientAppWriteResult> DeleteKey(int keyId, string author, CancellationToken ct)
    {
        var key = await FindKeyAsync(keyId, ct);
        if (key is null)
        {
            return KeyNotFound();
        }

        var name = await AppNameAsync(key.ClientAppId, ct);
        _context.Set<ClientAppKey>().Remove(key);
        if (!await TrySaveAsync(ct))
        {
            return KeyNotFound();
        }

        _logger.LogInformation(
            "Ingest key {KeyPrefix}… of frontend application '{Application}' deleted by {Author}",
            ClientAppValidation.LoggedKey(key.Key),
            name,
            MetricAnnotationValidation.NormalizeAuthor(author));
        await AnnounceAsync();

        return Done(keyId);
    }

    private static ClientAppKey NewKey(int appId, string? label, string author, DateTime now)
        => new()
        {
            ClientAppId = appId,
            Key = ClientAppValidation.GenerateKey(),
            Label = label,
            CreatedAt = now,
            CreatedBy = author,
        };

    private static ClientAppWriteResult Done(int id)
        => new()
        {
            Status = ClientAppWriteStatus.Done,
            Id = id,
        };

    private static ClientAppWriteResult Invalid(string error)
        => new()
        {
            Status = ClientAppWriteStatus.Invalid,
            Error = error,
        };

    private static ClientAppWriteResult NameTaken(string name)
        => new()
        {
            Status = ClientAppWriteStatus.NameTaken,
            Error = $"A frontend application named '{name}' already exists.",
        };

    private static ClientAppWriteResult AppNotFound()
        => new()
        {
            Status = ClientAppWriteStatus.NotFound,
            Error = "The frontend application no longer exists.",
        };

    private static ClientAppWriteResult KeyNotFound()
        => new()
        {
            Status = ClientAppWriteStatus.NotFound,
            Error = "The ingest key no longer exists.",
        };

    private Task<List<string>> NamesAsync(CancellationToken ct)
        => _context.Set<ClientApp>()
            .AsNoTracking()
            .Select(x => x.Name)
            .ToListAsync(ct);

    private Task<string?> AppNameAsync(int id, CancellationToken ct)
        => _context.Set<ClientApp>()
            .AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => (string?)x.Name)
            .FirstOrDefaultAsync(ct);

    private Task<ClientApp?> FindAppAsync(int id, CancellationToken ct)
        => _context.Set<ClientApp>()
            .Where(x => x.Id == id)
            .FirstOrDefaultAsync(ct);

    private Task<ClientAppKey?> FindKeyAsync(int id, CancellationToken ct)
        => _context.Set<ClientAppKey>()
            .Where(x => x.Id == id)
            .FirstOrDefaultAsync(ct);

    // False when the row was deleted after it was read: the write then matches no row.
    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await _context.SaveChangesAsync(ct);

            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();

            return false;
        }
    }

    // Not with the request's token: the change is saved, and a caller that went away must not keep it from applying.
    private Task AnnounceAsync() => NotificationDispatch.DispatchAsync([new Notification(NotificationKind.ClientKeysChanged, null)], _signals, _transport, CancellationToken.None);
}
