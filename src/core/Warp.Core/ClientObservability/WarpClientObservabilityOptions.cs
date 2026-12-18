using Warp.Core.Observability;

namespace Warp.Core.ClientObservability;

/// <summary>
/// Configuration for client (browser) observability (§8.27), set via <c>opt.AddClientObservability(o =&gt; …)</c>
/// in the <c>AddWarp</c> lambda. All values are plain config (no <c>HttpContext</c> dependency), so the options
/// live in Core; the HTTP binding (<c>MapWarpClientObservability</c>) reads the ingest-facing knobs
/// (keys/origins/limits) and Core reads the recording knobs (sink/capture/cardinality). Log-retention is
/// global on <c>WarpConfiguration</c> (§8.22).
/// </summary>
public sealed class WarpClientObservabilityOptions
{
    internal const string IngestKeyObsoleteMessage =
        "Ingest keys are no longer needed: name the application with data-app on the script tag, and allow a page on another origin "
        + "with AllowOrigin. Configured keys keep working until they are removed in a later major version.";

    /// <summary>Where completed events are routed (§8.24). <c>Otel</c> skips the DB recorder/flusher; the meters still fire.</summary>
    public RecordingSink Sink { get; set; } = RecordingSink.Database;

    /// <summary>The path the ingest endpoint + browser script are mapped at by <c>MapWarpClientObservability()</c>. The script is served at <c>{IngestPath}/client.js</c>.</summary>
    public string IngestPath { get; set; } = "/warp/ingest";

    /// <summary>Public write-only ingest keys and the application each one writes as. A key wins over the name the page sends.</summary>
#pragma warning disable S1133 // Kept until the next major version: hosts with keys configured keep working.
    [Obsolete(IngestKeyObsoleteMessage)]
#pragma warning restore S1133
    public IDictionary<string, string> IngestKeys { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Browser origins that may post, besides the endpoint's own. See <see cref="AllowOrigin"/>, which also
    /// checks the value.
    /// </summary>
    public ISet<string> AllowedOrigins { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How many different <c>data-app</c> names a process accepts at a time. A name that sent nothing for an hour gives its
    /// place to a new one, and a request without events takes none. Requests for a further name are refused and counted, so
    /// forged requests cannot fill the dashboard.
    /// </summary>
    public int MaxFrontendNames { get; set; } = 50;

    /// <summary>Capture the caller IP (PII, §1.2) — off by default; opt in explicitly.</summary>
    public bool CaptureRemoteIp { get; set; }

    public bool CaptureUserAgent { get; set; } = true;

    /// <summary>
    /// Record the API requests the page makes. Off: the browser script leaves <c>fetch</c> alone, so there are no
    /// request events, no fetch breadcrumbs and no trace or session headers on the page's calls; the ingest
    /// endpoint ignores request events and fetch breadcrumbs from an older script.
    /// </summary>
    public bool CaptureRequests { get; set; } = true;

    /// <summary>Record the breadcrumb trail (clicks, navigations, fetches) of an error. Off: the script keeps none and the ingest endpoint stores none.</summary>
    public bool CaptureBreadcrumbs { get; set; } = true;

    /// <summary>Keep the session id in the browser's <c>sessionStorage</c>, so it survives a page load. Off: the id lives in memory, nothing is stored in the browser, and every page load is a new session.</summary>
    public bool PersistSessionId { get; set; } = true;

    /// <summary>Byte cap for each captured string field (message/stack/properties/breadcrumbs), truncated on ingest.</summary>
    public int MaxCapturedBodySize { get; set; } = 8 * 1024;

    /// <summary>Hard cap on a single ingest POST body; larger ⇒ 413, dropped.</summary>
    public int MaxIngestBytes { get; set; } = 64 * 1024;

    /// <summary>Max events accepted in one batch; the rest are dropped.</summary>
    public int MaxEventsPerBatch { get; set; } = 100;

    /// <summary>Per-caller-IP in-memory request cap (requests/minute) — a public endpoint spam guard, checked before the body is read. Keyed on IP (not the public DSN key) and never DB-backed (the ingest path must not touch the DB).</summary>
    public int RateLimitPerMinute { get; set; } = 6_000;

    /// <summary>
    /// Per-application in-memory cap on the events one process accepts for storage (events/minute), whoever sends them.
    /// Bounds the rows written per minute for each frontend; events beyond it are dropped and counted with the client's
    /// dropped records. Applies only where events are stored (not with <c>Sink = Otel</c>). Zero or less: no cap.
    /// </summary>
    public int MaxEventsPerApplicationPerMinute { get; set; } = 60_000;

    /// <summary>Cardinality caps for the per-name aggregate dimension (§8.19); names beyond the cap fold to <c>{other}</c>.</summary>
    public int MaxDistinctErrorNames { get; set; } = 200;

    public int MaxDistinctEventNames { get; set; } = 200;

    /// <summary>Cap on distinct log levels folded into aggregates; beyond it, levels collapse to <c>{other}</c> (a hostile client can send arbitrary level strings).</summary>
    public int MaxDistinctLogNames { get; set; } = 50;

    /// <summary>Property keys whose values are redacted before storage (case-insensitive, §1.2). Prepopulated with common secrets; fully overridable.</summary>
    public ISet<string> RedactedKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "password", "token", "secret", "apikey", "api_key",
    };

    /// <summary>
    /// Allows browsers on <paramref name="origin"/> (scheme, host and port, such as <c>https://shop.example.com</c>) to send
    /// events. The endpoint's own origin needs no call.
    /// </summary>
    public WarpClientObservabilityOptions AllowOrigin(string origin)
    {
        if (!ClientFrontend.TryNormalizeOrigin(origin, out var normalized))
        {
            throw new ArgumentException($"'{origin}' is not an origin. Use scheme, host and port only, such as https://shop.example.com.", nameof(origin));
        }

        AllowedOrigins.Add(normalized);

        return this;
    }

    /// <summary>The URL patterns registered by <see cref="RedactUrl"/>.</summary>
    public ClientUrlRedactor UrlRedactor { get; } = new();

    /// <summary>
    /// Registers a URL pattern whose matches are stored as the pattern itself, for paths that carry a secret:
    /// <c>RedactUrl("/success/{key}")</c> stores <c>/success/abc123</c> as <c>/success/{key}</c>. Applied by the
    /// browser script before an event is sent, and again at ingest to every field that can hold a URL.
    /// <para>
    /// Segments are literal text (case ignored), <c>{name}</c> for one whole segment, or a last <c>{**name}</c> for
    /// all that follows. The pattern matches anywhere in a path and a longer path matches too, its extra segments
    /// kept. In free text a match runs to the next slash, whitespace or double quote, so it takes a stack frame's line
    /// and column with it. The query string and fragment of a matched URL are dropped. Constraints, optional parameters, default
    /// values and a parameter inside a segment are not supported, the first segment must be literal, and a pattern
    /// has at most 256 characters and a parameter name at most 32.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">The pattern is not valid.</exception>
    public WarpClientObservabilityOptions RedactUrl(string pattern)
    {
        UrlRedactor.Add(pattern);

        return this;
    }

    /// <summary>Registers a DSN: a public write-only <paramref name="key"/> that authorizes writes as <paramref name="application"/>.</summary>
#pragma warning disable S1133 // Kept until the next major version: hosts with keys configured keep working.
    [Obsolete(IngestKeyObsoleteMessage)]
#pragma warning restore S1133
    public WarpClientObservabilityOptions AddIngestKey(string application, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        IngestKeys[key] = application;

        return this;
    }
}
