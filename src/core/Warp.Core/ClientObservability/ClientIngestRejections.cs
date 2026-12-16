using System.ComponentModel;
using Warp.Core.Logging;

namespace Warp.Core.ClientObservability;

/// <summary>Why the ingest endpoint refused a request (§8.27).</summary>
public enum ClientIngestRejection
{
    /// <summary>The page's origin is not on the allowed list. A browser stops at the preflight, so that is what is counted.</summary>
    OriginNotAllowed = 1,

    /// <summary>No usable <c>Origin</c> header and no ingest key, so nothing says which frontend it is.</summary>
    OriginMissing = 2,

    /// <summary>An ingest key was sent and no process setting knows it.</summary>
    UnknownKey = 3,

    /// <summary>The name in <c>data-app</c> is too long or has a character that is not allowed.</summary>
    InvalidName = 4,

    /// <summary><c>MaxFrontendNames</c> names are in use already.</summary>
    TooManyNames = 5,

    RateLimited = 6,

    TooLarge = 7,

    Malformed = 8,
}

/// <summary>
/// Counts refused ingest requests per reason and origin in memory, for <c>ClientIngestRejectionFlusher</c> to store (§8.27). An
/// origin is whatever the request claims, so only <see cref="MaxOriginsPerHour"/> distinct ones are kept per hour; the
/// rest count as <see cref="OtherOrigin"/>.
/// </summary>
/// <remarks>Public for the HTTP binding only; not for applications.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ClientIngestRejections
{
    public const int MaxOriginsPerHour = 20;

    public const string OtherOrigin = "{other}";

    public const string NoOrigin = "{none}";

    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly HashSet<string> _origins = new(StringComparer.Ordinal);
    private Dictionary<(ClientIngestRejection Reason, string Origin, DateTime Hour), int> _counts = [];
    private long _hour;

    public ClientIngestRejections(TimeProvider timeProvider) => _timeProvider = timeProvider;

    public void Track(ClientIngestRejection reason, string? origin)
    {
        WarpTelemetry.RecordClientRequestRejected(ClientIngestRejectionKeys.Token(reason));

        var name = Describe(origin);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        lock (_gate)
        {
            if (hour.Ticks != _hour)
            {
                _hour = hour.Ticks;
                _origins.Clear();
            }

            if (name.StartsWith("http", StringComparison.Ordinal) && !_origins.Contains(name))
            {
                if (_origins.Count >= MaxOriginsPerHour)
                {
                    name = OtherOrigin;
                }
                else
                {
                    _origins.Add(name);
                }
            }

            _counts[(reason, name, hour)] = _counts.GetValueOrDefault((reason, name, hour)) + 1;
        }
    }

    internal IReadOnlyDictionary<(ClientIngestRejection Reason, string Origin, DateTime Hour), int> Drain()
    {
        lock (_gate)
        {
            var drained = _counts;
            _counts = [];

            return drained;
        }
    }

    // A count keeps the hour of its refusals. One older than the dashboard's day is shown nowhere, so it goes.
    internal void PutBack(IReadOnlyDictionary<(ClientIngestRejection Reason, string Origin, DateTime Hour), int> counts)
    {
        var oldest = _timeProvider.GetUtcNow().UtcDateTime - TimeSpan.FromHours(24);
        lock (_gate)
        {
            foreach (var (key, count) in counts.Where(x => x.Key.Hour >= oldest))
            {
                _counts[key] = _counts.GetValueOrDefault(key) + count;
            }
        }
    }

    private static string Describe(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return NoOrigin;
        }

        return ClientFrontend.TryNormalizeOrigin(origin, out var normalized) ? normalized : OtherOrigin;
    }
}
