using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Warp.Core.ClientObservability;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Observability;
using Warp.Http.Observability;

namespace Warp.Http.ClientObservability;

/// <summary>
/// Maps the public browser ingest endpoint (§8.27): <c>POST {IngestPath}</c> accepts a batch of client events,
/// <c>GET {IngestPath}/client.js</c> serves the shipped browser script. Needs only <c>AddWarp</c>. A page is on the
/// endpoint's own origin or on an allowed one, and names its application itself (<c>data-app</c>) or is shown by its host.
/// A script can forge all of that: the per-IP rate limit, the size and batch caps and the cap on names bound it. Recording
/// is lossy: a full buffer drops (<c>warp.client.events.dropped</c>); the browser is never blocked or failed.
/// </summary>
public static class WarpClientObservabilityEndpoints
{
    // The ClientEventLog column lengths (characters). A UTF-8 byte cap never holds more characters than bytes, so a value
    // cut to one of these fits its column. ClientIngestColumnLimitTests holds every stored field to the model.
    private const int NameColumn = 512;
    private const int LevelColumn = 32;
    private const int MessageColumn = 4096;
    private const int UrlColumn = 2048;
    private const int SessionColumn = 128;
    private const int ReleaseColumn = 128;
    private const int UserAgentColumn = 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Breadcrumbs are stored as JSON and read as JSON, never written into a page: keep them readable.
    private static readonly JsonSerializerOptions BreadcrumbJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IEndpointRouteBuilder MapWarpClientObservability(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var frontends = app.ServiceProvider.GetService<ClientFrontends>()
            ?? throw new InvalidOperationException("MapWarpClientObservability() requires AddWarp<TContext>() or AddWarpServer<TContext>().");
        var options = app.ServiceProvider.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;
        var path = options.IngestPath;
        frontends.MarkMapped(null);

        // The path the page posts to, MapGroup prefixes included: only the built endpoint knows it.
        app.MapPost(path, (Delegate)IngestAsync)
            .AllowAnonymous()
            .Add(x =>
            {
                if (x is RouteEndpointBuilder route)
                {
                    frontends.MarkMapped(LiteralPath(route.RoutePattern));
                }
            });
        app.MapMethods(path, ["OPTIONS"], (Delegate)Preflight).AllowAnonymous();
        app.MapGet(path + "/client.js", ScriptHandler(options)).AllowAnonymous();

        return app;
    }

    // The script carries this server's options, so it is rendered once and revalidated on every use: a cached
    // copy must not keep running without a pattern that was added since.
    private static Delegate ScriptHandler(WarpClientObservabilityOptions options)
    {
        var script = Encoding.UTF8.GetBytes(WarpClientScript.Render(options));
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(SHA256.HashData(script).AsSpan(0, 8))}\"");

        return (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-cache";

            return Results.Bytes(script, "text/javascript; charset=utf-8", entityTag: tag);
        };
    }

    // Null for a pattern with a parameter (a prefix such as /{tenant}): it is no single address to put in a script tag.
    private static string? LiteralPath(RoutePattern pattern)
        => pattern.Parameters.Count > 0
            ? null
            : "/" + string.Join('/', pattern.PathSegments.SelectMany(x => x.Parts).OfType<RoutePatternLiteralPart>().Select(x => x.Content));

    private static IResult Preflight(HttpContext ctx)
    {
        var frontends = ctx.RequestServices.GetRequiredService<ClientFrontends>();
        var origin = ctx.Request.Headers.Origin.ToString();

        // A browser sends no preflight to its own origin: what ApplyCors grants is the whole answer.
        if (!string.IsNullOrEmpty(origin) && !frontends.IsOriginAllowed(origin))
        {
            // A browser stops here and never sends the events, so this is the only sign of a site that is not allowed.
            Track(ctx, ClientIngestRejection.OriginNotAllowed);
        }

        ApplyCors(ctx, frontends);
        ctx.Response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
        ctx.Response.Headers.AccessControlAllowHeaders = "content-type, x-warp-key";

        return Results.NoContent();
    }

    private static async Task<IResult> IngestAsync(HttpContext ctx)
    {
        var options = ctx.RequestServices.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

        // Before the body is read. A request without an Origin is decided below: it needs a key, because nothing else says which frontend it is.
        var frontends = ctx.RequestServices.GetRequiredService<ClientFrontends>();
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsAllowedOrigin(ctx, frontends, origin))
        {
            return Reject(ctx, ClientIngestRejection.OriginNotAllowed, StatusCodes.Status403Forbidden);
        }

        ApplyCors(ctx, frontends);

        // Rate-limit per CALLER IP, BEFORE the body read/parse: origin, name and key are all the caller's word, so the IP
        // is the only meaningful abuse dimension. One token per request bounds floods of refused posts cheaply. The
        // address is the connection's: behind a proxy the host's forwarded-headers middleware sets it (we never read
        // X-Forwarded-For ourselves); IPv6 callers share their /64.
        var limiter = ctx.RequestServices.GetRequiredService<ClientIngestRateLimiter>();
        var rateKey = ClientIngestRateLimiter.Key(ctx.Connection.RemoteIpAddress);
        if (!limiter.TryAcquire(rateKey, 1))
        {
            return Reject(ctx, ClientIngestRejection.RateLimited, StatusCodes.Status429TooManyRequests);
        }

        if (ctx.Request.ContentLength is long declared && declared > options.MaxIngestBytes)
        {
            return Reject(ctx, ClientIngestRejection.TooLarge, StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadCappedAsync(ctx.Request.Body, options.MaxIngestBytes, ctx.RequestAborted);
        if (body is null)
        {
            return Reject(ctx, ClientIngestRejection.TooLarge, StatusCodes.Status413PayloadTooLarge);
        }

        ClientIngestEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ClientIngestEnvelope>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return Reject(ctx, ClientIngestRejection.Malformed, StatusCodes.Status400BadRequest);
        }

        // All events first: a secret in the URL of one can be in the message of another.
        var events = envelope?.Events ?? [];
        var accepted = Math.Min(events.Count, options.MaxEventsPerBatch);
        var read = events.Take(accepted).Select(ReadEvent).ToList();
        var urls = options.UrlRedactor.ForUrls(read.SelectMany(UrlsOf));

#pragma warning disable CS0618 // Keys stay honoured until they are removed. Header wins; body is the sendBeacon fallback.
        var key = ctx.Request.Headers["x-warp-key"].ToString();
        if (string.IsNullOrEmpty(key))
        {
            key = ReadString(envelope?.Key) ?? string.Empty;
        }

        string? application;
        if (!string.IsNullOrEmpty(key))
        {
            // Never falls back to the page's own name: a typo in a key would otherwise move events without a sign.
            if (!options.IngestKeys.TryGetValue(key, out application))
            {
                return Reject(ctx, ClientIngestRejection.UnknownKey, StatusCodes.Status401Unauthorized);
            }
        }
#pragma warning restore CS0618
        else if (string.IsNullOrEmpty(origin))
        {
            return Reject(ctx, ClientIngestRejection.OriginMissing, StatusCodes.Status403Forbidden);
        }
        else if (!frontends.TryResolve(ReadAppName(envelope?.App, urls), NamingOrigin(ctx, origin), claim: read.Count > 0, out application, out var rejection))
        {
            return Reject(ctx, rejection, rejection == ClientIngestRejection.InvalidName ? StatusCodes.Status400BadRequest : StatusCodes.Status403Forbidden);
        }

        if (events.Count == 0)
        {
            return Results.NoContent();
        }

        var session = ReadString(envelope!.Session);

        // The release is the application's own word, kept whole or not at all: a redacted or cut copy would list one release twice.
        var release = FitsWhole(KeptWhole(ReadString(envelope.Release), urls), ReleaseColumn);

        var recorder = ctx.RequestServices.GetService<IClientEventRecorder>();
        var budget = ctx.RequestServices.GetRequiredKeyedService<ClientIngestRateLimiter>(ClientIngestRateLimiter.ApplicationBudgetKey);
        var time = ctx.RequestServices.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow().UtcDateTime;

        var remoteIp = options.CaptureRemoteIp ? ctx.Connection.RemoteIpAddress?.ToString() : null;
        var userAgent = options.CaptureUserAgent ? ctx.Request.Headers.UserAgent.ToString() : null;

        // The same for every event, so redacted once.
        var batch = new BatchContext(
            application,
            Truncate(urls.RedactText(session), SessionColumn),
            release,
            remoteIp,
            Truncate(urls.RedactText(userAgent), UserAgentColumn),
            urls,
            options,
            now);
        if (events.Count > accepted)
        {
            // Batch-cap truncation is a drop too — count it so it isn't silent (mirrors the buffer-full and
            // unrecognized-type drops below).
            WarpTelemetry.ClientEventsDropped.Add(events.Count - accepted);
            DroppedRecordCounters.Track(DropPipeline.Client, events.Count - accepted);
        }

        foreach (var evt in read)
        {
            var record = TryBuildRecord(evt, batch);
            if (record is null)
            {
                // Unrecognized event type or an event that could not be read — dropped, but counted so it isn't silent (mirrors the buffer-full drop).
                WarpTelemetry.ClientEventsDropped.Add(1);
                DroppedRecordCounters.Track(DropPipeline.Client, 1);

                continue;
            }

            // Switched off on purpose, so not a drop: an older cached script still sends them.
            if (record.Type == ClientEventType.Request && !options.CaptureRequests)
            {
                continue;
            }

            // Rows stored per application and minute are bounded, whoever sends them: past the budget an event is dropped and counted.
            if (recorder is not null && options.Sink != RecordingSink.Otel && !budget.TryAcquire(application, 1))
            {
                WarpTelemetry.ClientEventsDropped.Add(1);
                DroppedRecordCounters.Track(DropPipeline.Client, 1);

                continue;
            }

            // Meters are always-on (independent of sink §8.24); recorder is absent under Otel-only.
            WarpTelemetry.RecordClientEvent(record.Type, application);

            // Only allowlisted Core Web Vitals become a meter tag — an arbitrary browser-sent vital name must
            // never explode meter cardinality on this public endpoint (§1.2 / §8.19).
            if (record.Type == ClientEventType.Vital && record.Value.HasValue && record.Name is not null && ClientEventCardinality.KnownVitals.Contains(record.Name))
            {
                WarpTelemetry.RecordClientVital(record.Name.ToUpperInvariant(), record.Value.Value, application);
            }

            if (recorder is not null && !recorder.Record(record))
            {
                WarpTelemetry.ClientEventsDropped.Add(1);
                DroppedRecordCounters.Track(DropPipeline.Client, 1);
            }
        }

        return Results.NoContent();
    }

    // A name that repeats a secret of the batch's URLs is not kept: the frontend is then shown by its host. The redacted text
    // is no valid name, so passing it on would cost the whole batch. The script does the same.
    private static string? ReadAppName(JsonElement? app, ClientUrlRedaction urls) => KeptWhole(ReadString(app), urls);

    // A text the application sets (its name, its release) that repeats a secret of the batch's URLs is dropped, not
    // redacted: the redacted text would be a second spelling of the same name or release.
    private static string? KeptWhole(string? text, ClientUrlRedaction urls) =>
        string.Equals(urls.RedactText(text), text, StringComparison.Ordinal) ? text : null;

    private static string? FitsWhole(string? text, int maxBytes) =>
        text is null || Encoding.UTF8.GetByteCount(text) <= maxBytes ? text : null;

    // One event a client got wrong must not cost the rest of the batch. It is dropped whole: storing what could not
    // be redacted is the one thing not to fall back to.
    private static ClientEventRecord? TryBuildRecord(ClientIngestEvent? evt, BatchContext batch)
    {
        try
        {
            return evt is null ? null : BuildRecord(evt, batch);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ClientIngestEvent? ReadEvent(JsonElement json)
    {
        try
        {
            return json.Deserialize<ClientIngestEvent>(JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The fields that are a URL by definition, not text that may hold one.
    private static IEnumerable<string?> UrlsOf(ClientIngestEvent? evt)
    {
        if (evt is null)
        {
            yield break;
        }

        yield return evt.Url;

        if (evt.Breadcrumbs is not { ValueKind: JsonValueKind.Array } breadcrumbs)
        {
            yield break;
        }

        foreach (var breadcrumb in breadcrumbs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
        {
            foreach (var property in breadcrumb.EnumerateObject().Where(x => IsUrlData(breadcrumb, x)))
            {
                yield return SplitUrlData(ReadText(property.Value.GetString), IsBreadcrumbOfType(breadcrumb, "fetch")).Url;
            }
        }
    }

    private static ClientEventRecord? BuildRecord(ClientIngestEvent evt, BatchContext batch)
    {
        if (!TryParseType(evt.Type, out var type))
        {
            return null;
        }

        var options = batch.Options;
        var max = options.MaxCapturedBodySize;
        var urls = batch.Urls;

        // Every client-sent string goes through the URL patterns, whatever the script did with them: an old cached
        // script or a hand-made post must not get past them. Redact before truncating, or a cut pattern no longer
        // matches.
        return new ClientEventRecord
        {
            Application = batch.Application,
            Type = type,
            Name = Truncate(urls.RedactText(evt.Name), NameColumn),
            Level = Truncate(urls.RedactText(evt.Level), LevelColumn),
            Message = Truncate(urls.RedactText(evt.Message), Math.Min(max, MessageColumn)),
            Stack = Truncate(urls.RedactText(evt.Stack), max),
            Value = evt.Value,
            Url = Truncate(urls.RedactUrl(evt.Url), UrlColumn),
            TraceId = ParseTraceId(evt.TraceId),
            SessionId = batch.Session,
            Release = batch.Release,
            UserAgent = batch.UserAgent,
            RemoteIp = batch.RemoteIp,
            Properties = RedactAndSerialize(evt.Props, batch, max),
            Breadcrumbs = options.CaptureBreadcrumbs ? Truncate(SerializeBreadcrumbs(evt.Breadcrumbs, batch), max) : null,
            Timestamp = ClampTimestamp(evt.Ts, batch.Now),
        };
    }

    // The browser sends a W3C trace id as 32 lowercase hex chars; the server stores/joins it as a Guid in the
    // same "N" form used by EndpointCallLog.TraceId / Job.TraceId. Bad/short values (or the all-zero invalid
    // trace id) degrade to null rather than fault the request.
    private static Guid? ParseTraceId(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || !Guid.TryParseExact(raw, "N", out var traceId) || traceId == Guid.Empty)
        {
            return null;
        }

        return traceId;
    }

    private static bool TryParseType(string? raw, out ClientEventType type)
    {
        switch (raw?.ToUpperInvariant())
        {
            case "ERROR": type = ClientEventType.Error; return true;
            case "VITAL": type = ClientEventType.Vital; return true;
            case "LOG": type = ClientEventType.Log; return true;
            case "EVENT": type = ClientEventType.Event; return true;
            case "REQUEST": type = ClientEventType.Request; return true;
            default: type = default; return false;
        }
    }

    private static bool IsAllowedOrigin(HttpContext ctx, ClientFrontends frontends, string origin)
        => IsSameOrigin(ctx, origin) || frontends.IsOriginAllowed(origin);

    // A page on the endpoint's own origin needs no entry and no CORS grant. The browser's word decides when it gives one:
    // behind a proxy that ends TLS or rewrites Host, the request does not show the address the page was loaded from, and
    // a page on http://shop.test posting to https://shop.test is cross-site whatever the hosts say. Only without the
    // header (a plain-http endpoint, an old browser) do host and port decide, whatever the scheme.
    private static bool IsSameOrigin(HttpContext ctx, string origin)
    {
        var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0)
        {
            return string.Equals(fetchSite, "same-origin", StringComparison.Ordinal);
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && (ctx.Request.Host.Port is { } port ? port == uri.Port : uri.IsDefaultPort);
    }

    // A page with a strict referrer policy can send "null" to its own origin.
    private static string NamingOrigin(HttpContext ctx, string origin)
        => string.Equals(origin, "null", StringComparison.Ordinal) ? $"{ctx.Request.Scheme}://{ctx.Request.Host}" : origin;

    private static IResult Reject(HttpContext ctx, ClientIngestRejection reason, int statusCode)
    {
        Track(ctx, reason);

        return Results.StatusCode(statusCode);
    }

    private static void Track(HttpContext ctx, ClientIngestRejection reason)
        => ctx.RequestServices.GetRequiredService<ClientIngestRejections>().Track(reason, ctx.Request.Headers.Origin.ToString());

    private static void ApplyCors(HttpContext ctx, ClientFrontends frontends)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && frontends.IsOriginAllowed(origin))
        {
            ctx.Response.Headers.AccessControlAllowOrigin = origin;
            ctx.Response.Headers.Vary = "Origin";
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(Stream body, int max, CancellationToken ct)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }

        return buffer.ToArray();
    }

    private static string? RedactAndSerialize(JsonElement? props, BatchContext batch, int maxBytes)
    {
        if (props is null || props.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return Truncate(JsonSerializer.Serialize(Redact(props.Value, batch), JsonOptions), maxBytes);
    }

    // Apply the denylist at EVERY nesting level — a secret named `password`/`authorization` nested one or more
    // levels deep (warp.track('x', { user: { password: '…' } })) must redact too, not just top-level keys (§1.2).
    // Depth is bounded by System.Text.Json's parse-time max depth, so the recursion can't be driven unbounded.
    private static object? Redact(JsonElement element, BatchContext batch)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var properties = new RedactedProperties();
            foreach (var property in element.EnumerateObject())
            {
                var name = ReadText(() => property.Name);
                properties.Add(batch.Urls.RedactText(name)!, batch.Options.RedactedKeys.Contains(name) ? "[redacted]" : Redact(property.Value, batch));
            }

            return properties.Values;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().Select(x => Redact(x, batch)).ToList();
        }

        if (element.ValueKind == JsonValueKind.String && batch.Options.UrlRedactor.Rules.Count > 0)
        {
            return batch.Urls.RedactText(ReadText(element.GetString));
        }

        return RedactNumber(element, batch);
    }

    private static string? SerializeBreadcrumbs(JsonElement? element, BatchContext batch)
        => element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null
            : JsonSerializer.Serialize(CleanBreadcrumb(element.Value, batch, isClick: false), BreadcrumbJsonOptions);

    // Works on the parsed strings, never on the raw JSON text, where an escape (\/ or \u002f) would hide a URL.
    private static object? CleanBreadcrumb(JsonElement element, BatchContext batch, bool isClick)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            // A click crumb is TAG#id: its '#' is not a URL fragment.
            var isClickCrumb = IsBreadcrumbOfType(element, "click");
            var properties = new RedactedProperties();
            foreach (var property in element.EnumerateObject())
            {
                var value = IsUrlData(element, property)
                    ? CleanUrlData(ReadText(property.Value.GetString), IsBreadcrumbOfType(element, "fetch"), batch)
                    : CleanBreadcrumb(property.Value, batch, isClickCrumb);
                properties.Add(batch.Urls.RedactText(ReadText(() => property.Name))!, value);
            }

            return properties.Values;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            // An older cached script keeps fetch breadcrumbs whatever the server's switch says.
            return element.EnumerateArray()
                .Where(x => batch.Options.CaptureRequests || !IsBreadcrumbOfType(x, "fetch"))
                .Select(x => CleanBreadcrumb(x, batch, isClick))
                .ToList();
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = ReadText(element.GetString);

            return batch.Urls.RedactText(isClick ? text : WithoutQuery(text), hasRelativeUrls: true);
        }

        return RedactNumber(element, batch);
    }

    // An order number in a URL is often a number in a property. Only as a whole: part of one says nothing.
    private static object RedactNumber(JsonElement element, BatchContext batch)
    {
        if (element.ValueKind != JsonValueKind.Number)
        {
            return element;
        }

        // 12345678.0 and 1.2345678E7 are the same number.
        var label = batch.Urls.LabelOf(element.GetRawText())
            ?? (element.TryGetDecimal(out var number) ? batch.Urls.LabelOf(number.ToString("G29", CultureInfo.InvariantCulture)) : null);

        return label is null ? element : label;
    }

    private static string CleanUrlData(string data, bool isFetch, BatchContext batch)
    {
        var (method, url, status) = SplitUrlData(data, isFetch);

        return method + batch.Urls.RedactUrl(url) + status;
    }

    // Not TryGetProperty / ValueEquals: they throw on half a surrogate pair, in any name of the object.
    private static bool IsBreadcrumbOfType(JsonElement element, string type)
        => element.ValueKind == JsonValueKind.Object
            && element.EnumerateObject().Any(x =>
                x.Value.ValueKind == JsonValueKind.String
                && string.Equals(ReadText(() => x.Name), "type", StringComparison.Ordinal)
                && string.Equals(ReadText(x.Value.GetString), type, StringComparison.Ordinal));

    private static bool IsUrlData(JsonElement breadcrumb, JsonProperty property)
        => property.Value.ValueKind == JsonValueKind.String
            && string.Equals(ReadText(() => property.Name), "data", StringComparison.Ordinal)
            && (IsBreadcrumbOfType(breadcrumb, "navigation") || IsBreadcrumbOfType(breadcrumb, "fetch"));

    private static string WithoutQuery(string url)
    {
        var end = url.AsSpan().IndexOfAny('?', '#');

        return end < 0 ? url : url[..end];
    }

    // "GET /orders?x=1#top -> 200" is "GET ", "/orders" and " -> 200"; a navigation crumb is the URL alone. Only a
    // number is a status: anything else after an arrow is part of the URL's query, which goes.
    private static (string Method, string Url, string Status) SplitUrlData(string data, bool isFetch)
    {
        if (!isFetch)
        {
            return (string.Empty, WithoutQuery(data), string.Empty);
        }

        var space = data.IndexOf(' ', StringComparison.Ordinal);
        var method = space > 0 && data.AsSpan(0, space).IndexOfAnyExceptInRange('A', 'Z') < 0 ? data[..(space + 1)] : string.Empty;

        var arrow = data.LastIndexOf(" -> ", StringComparison.Ordinal);
        var hasStatus = arrow >= method.Length && data.Length > arrow + 4 && data.AsSpan(arrow + 4).IndexOfAnyExceptInRange('0', '9') < 0;
        var end = hasStatus ? arrow : data.Length;

        return (method, WithoutQuery(data[method.Length..end]), data[end..]);
    }

    // Null when it is not a string or not readable: a session id or release nobody can read identifies nothing.
    private static string? ReadString(JsonElement? element)
    {
        try
        {
            return element is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // JSON may carry half of a surrogate pair (a browser escapes one it cut), which is not readable as text. One
    // odd string must not fail the batch.
    private static string ReadText(Func<string?> read)
    {
        try
        {
            return read() ?? string.Empty;
        }
        catch (InvalidOperationException)
        {
            return "[unreadable]";
        }
    }

    private static DateTime ClampTimestamp(long? unixMs, DateTime now)
    {
        if (unixMs is null)
        {
            return now;
        }

        // A crafted out-of-range value (e.g. long.MaxValue) throws — never let it fault the request (the
        // ingest path must not fail the caller, §8.27); fall back to now.
        DateTime ts;
        try
        {
            ts = DateTimeOffset.FromUnixTimeMilliseconds(unixMs.Value).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return now;
        }

        // Reject nonsense client clocks: no further back than a day, no further ahead than 5 minutes.
        if (ts < now.AddDays(-1) || ts > now.AddMinutes(5))
        {
            return now;
        }

        return ts;
    }

    private static string? Truncate(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        // Single pass: this runs on a public endpoint over caller-supplied strings, so it must stay linear.
        return HttpCaptureHelpers.PrefixWithinBytes(value, maxBytes);
    }

    private sealed record BatchContext(
        string Application,
        string? Session,
        string? Release,
        string? RemoteIp,
        string? UserAgent,
        ClientUrlRedaction Urls,
        WarpClientObservabilityOptions Options,
        DateTime Now);
}
