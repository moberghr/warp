using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Warp.Core.ClientObservability;

/// <summary>
/// The ingest keys this process accepts (§8.27), all in memory: the endpoint is public, so a request must never reach
/// the database. Keys from code are read from the options; the dashboard's are replaced as a whole by
/// <c>ClientIngestKeyRefresher</c>. A key in code wins over the same key in the database. Disabled keys are left out of
/// the table, so nothing tells them from unknown ones.
/// </summary>
public sealed class ClientIngestKeyTable
{
    private readonly WarpClientObservabilityOptions _options;
    private readonly ConcurrentDictionary<int, DateTime> _used = new();
    private Snapshot _stored = Snapshot.Empty;

    public ClientIngestKeyTable(IOptions<WarpClientObservabilityOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options.Value;
    }

    /// <summary>True when there is no key at all, in code or enabled in the dashboard: ingest is switched off.</summary>
    public bool IsEmpty => _options.IngestKeys.Count == 0 && Volatile.Read(ref _stored).Keys.Count == 0;

    public bool TryResolve(string? key, [NotNullWhen(true)] out ClientIngestKey? resolved)
    {
        resolved = null;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (_options.IngestKeys.TryGetValue(key, out var application))
        {
            resolved = new ClientIngestKey(application);

            return true;
        }

        return Volatile.Read(ref _stored).Keys.TryGetValue(key, out resolved);
    }

    /// <summary>
    /// Whether any application may be posted to from <paramref name="origin"/>. For the checks made before the key is
    /// known: a preflight carries none, and a beacon has it in the body.
    /// </summary>
    public bool IsOriginKnown(string origin)
        => _options.AllowedOrigins.Contains(origin) || Volatile.Read(ref _stored).Origins.Contains(origin);

    /// <summary>Whether <paramref name="key"/> may be used from <paramref name="origin"/>: the origins in code apply to every key, an application's own to its keys only.</summary>
    public bool IsOriginAllowed(ClientIngestKey key, string origin)
    {
        ArgumentNullException.ThrowIfNull(key);

        return _options.AllowedOrigins.Contains(origin) || key.AllowedOrigins.Contains(origin);
    }

    /// <summary>Notes that a request with this key was accepted. In memory; the refresher writes it later.</summary>
    public void MarkUsed(ClientIngestKey key, DateTime at)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (key.StoredKeyId is { } id)
        {
            _used[id] = at;
        }
    }

    internal void Replace(IEnumerable<KeyValuePair<string, ClientIngestKey>> keys)
        => Volatile.Write(ref _stored, new Snapshot(keys.ToFrozenDictionary(StringComparer.Ordinal)));

    internal IReadOnlyList<KeyValuePair<int, DateTime>> TakeUsed(Func<int, bool> isDue)
    {
        var taken = new List<KeyValuePair<int, DateTime>>();
        foreach (var id in _used.Keys.Where(isDue))
        {
            if (_used.TryRemove(id, out var at))
            {
                taken.Add(KeyValuePair.Create(id, at));
            }
        }

        return taken;
    }

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new(new Dictionary<string, ClientIngestKey>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal));

        public Snapshot(FrozenDictionary<string, ClientIngestKey> keys)
        {
            Keys = keys;
            Origins = keys.Values
                .SelectMany(x => x.AllowedOrigins)
                .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        }

        public FrozenDictionary<string, ClientIngestKey> Keys { get; }

        public FrozenSet<string> Origins { get; }
    }
}

/// <summary>What an accepted ingest key stands for: the trusted application name, and its own origins when it is managed in the dashboard.</summary>
public sealed class ClientIngestKey
{
    internal ClientIngestKey(string application, int? storedKeyId = null, FrozenSet<string>? allowedOrigins = null)
    {
        Application = application;
        StoredKeyId = storedKeyId;
        AllowedOrigins = allowedOrigins ?? [];
    }

    public string Application { get; }

    internal int? StoredKeyId { get; }

    internal FrozenSet<string> AllowedOrigins { get; }
}
