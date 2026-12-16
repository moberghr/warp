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
    private readonly int _maxNames;
    private readonly FrozenSet<string> _allowedOrigins;
    private readonly FrozenSet<string> _unnamedOnAllowedOrigins;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ClientFrontends(IOptions<WarpClientObservabilityOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _maxNames = options.Value.MaxFrontendNames;
        _allowedOrigins = options.Value.AllowedOrigins
            .Select(x => ClientFrontend.TryNormalizeOrigin(x, out var normalized) ? normalized : x)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _unnamedOnAllowedOrigins = _allowedOrigins
            .Where(x => ClientFrontend.TryNormalizeOrigin(x, out _))
            .Select(ClientFrontend.Unnamed)
            .ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>The path this process maps the ingest endpoint at; null until it does.</summary>
    public string? IngestPath { get; private set; }

    public void MarkMapped(string ingestPath) => IngestPath = ingestPath;

    public bool IsOriginAllowed(string origin) => _allowedOrigins.Contains(origin);

    /// <summary>
    /// The application a request without an ingest key is stored under: <paramref name="app"/> (<c>data-app</c>), else the
    /// host of <paramref name="origin"/>, marked as unnamed. The caller has checked that the origin may post.
    /// </summary>
    public bool TryResolve(string? app, string origin, [NotNullWhen(true)] out string? application, out ClientIngestRejection rejection)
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

        if (!_unnamedOnAllowedOrigins.Contains(name) && !TryAdmit(name))
        {
            rejection = ClientIngestRejection.TooManyNames;

            return false;
        }

        application = name;

        return true;
    }

    private bool TryAdmit(string name)
    {
        lock (_gate)
        {
            if (_names.Contains(name))
            {
                return true;
            }

            return _names.Count < _maxNames && _names.Add(name);
        }
    }
}
