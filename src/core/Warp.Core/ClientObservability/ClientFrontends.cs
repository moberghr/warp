using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Warp.Core.ClientObservability;

/// <summary>
/// What the ingest endpoint knows about frontends (§8.27): the allowed origins, and the names in use in this process. In
/// memory only, so a request never reads the database for it.
/// </summary>
/// <remarks>Public for the HTTP binding only; not for applications.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ClientFrontends
{
    /// <summary>How long a name must be silent before its place goes to another one.</summary>
    internal static readonly TimeSpan SilenceBeforeReuse = TimeSpan.FromHours(1);

    private readonly int _maxNames;
    private readonly TimeProvider _timeProvider;
    private readonly FrozenSet<string> _allowedOrigins;
    private readonly FrozenSet<string> _unnamedOnAllowedOrigins;
    private readonly FrozenDictionary<string, string> _keyNames;
    private readonly Dictionary<string, DateTimeOffset> _names = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ClientFrontends(IOptions<WarpClientObservabilityOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);

#pragma warning disable CS0618 // Keys keep working until they are removed.
        var keyNames = options.Value.IngestKeys.Values.Distinct(StringComparer.Ordinal).ToList();
#pragma warning restore CS0618
        var marked = keyNames.FirstOrDefault(ClientFrontend.IsUnnamed);
        if (marked is not null)
        {
            throw new InvalidOperationException(
                $"The ingest key application name '{marked}' starts with '~', which marks a frontend that sends no name. Rename it in AddIngestKey.");
        }

        // A database that compares keys ignoring case (SQL Server's default) stores one row for two spellings.
        var clash = keyNames
            .GroupBy(x => x.Trim(), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(x => x.Count() > 1);
        if (clash is not null)
        {
            throw new InvalidOperationException(
                $"The ingest key application names {string.Join(" and ", clash.Select(x => $"'{x}'"))} differ only in case or spaces, so they are one application. Give them one spelling in AddIngestKey.");
        }

        _keyNames = keyNames.ToFrozenDictionary(x => x.Trim(), x => x, StringComparer.OrdinalIgnoreCase);

        _maxNames = options.Value.MaxFrontendNames;
        _timeProvider = timeProvider;
        _allowedOrigins = options.Value.AllowedOrigins
            .Select(x => ClientFrontend.TryNormalizeOrigin(x, out var normalized) ? normalized : x)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _unnamedOnAllowedOrigins = _allowedOrigins
            .Where(x => ClientFrontend.TryNormalizeOrigin(x, out _))
            .Select(ClientFrontend.Unnamed)
            .ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>The path this process maps the ingest endpoint at; null until it does, or where it has no single path.</summary>
    public string? IngestPath { get; private set; }

    /// <summary>Whether this process maps the ingest endpoint, so its allowed origins are the endpoint's.</summary>
    public bool IsMapped { get; private set; }

    public void MarkMapped(string? ingestPath)
    {
        IngestPath = ingestPath;
        IsMapped = true;
    }

    public bool IsOriginAllowed(string origin) => _allowedOrigins.Contains(origin);

    /// <summary>
    /// The application a request without an ingest key is stored under: <paramref name="app"/> (<c>data-app</c>) spelled as a
    /// configured key's name that equals it ignoring case, else in lowercase; else the host of <paramref name="origin"/>, marked as unnamed. Only a request that stores something
    /// (<paramref name="claim"/>) takes one of the <c>MaxFrontendNames</c> places. The caller has checked that the origin may
    /// post.
    /// </summary>
    public bool TryResolve(string? app, string origin, bool claim, [NotNullWhen(true)] out string? application, out ClientIngestRejection rejection)
    {
        application = null;
        rejection = default;

        var name = app?.Trim();
        if (!string.IsNullOrEmpty(name))
        {
            if (!ClientFrontend.IsValidName(name))
            {
                rejection = ClientIngestRejection.InvalidName;

                return false;
            }

            // One stored form: a database that compares keys ignoring case would otherwise see two keys as one row. A
            // configured key's name keeps its spelling, so a page moving from the key to data-app keeps its history.
            name = _keyNames.GetValueOrDefault(name) ?? name.ToLowerInvariant();
        }
        else
        {
            if (!ClientFrontend.TryNormalizeOrigin(origin, out var normalized))
            {
                rejection = ClientIngestRejection.OriginMissing;

                return false;
            }

            name = ClientFrontend.Unnamed(normalized);
        }

        if (claim && !_unnamedOnAllowedOrigins.Contains(name) && !TryAdmit(name))
        {
            rejection = ClientIngestRejection.TooManyNames;

            return false;
        }

        application = name;

        return true;
    }

    // Forged names hold their places only while they keep coming; the check runs only when every place is taken.
    private bool TryAdmit(string name)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_names.ContainsKey(name) && _names.Count >= _maxNames)
            {
                foreach (var silent in _names.Where(x => now - x.Value >= SilenceBeforeReuse).Select(x => x.Key).ToList())
                {
                    _names.Remove(silent);
                }

                if (_names.Count >= _maxNames)
                {
                    return false;
                }
            }

            _names[name] = now;

            return true;
        }
    }
}
