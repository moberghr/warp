using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Warp.Core.ClientObservability;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Http.Observability;

namespace Warp.Http.ClientObservability;

/// <summary>
/// Maps the public browser ingest endpoint (§8.27): <c>POST {IngestPath}</c> accepts a batch of client events,
/// <c>GET {IngestPath}/client.js</c> serves the shipped browser script. Auth is a public write-only DSN key
/// (<c>x-warp-key</c> → the trusted application name); a CORS origin allowlist, an in-memory per-key rate
/// limit, and hard size/batch caps guard the public surface. Recording is lossy — a full buffer drops
/// (<c>warp.client.events.dropped</c>); the browser is never blocked or failed. Requires
/// <c>AddClientObservability()</c> in the <c>AddWarp</c> lambda.
/// </summary>
public static class WarpClientObservabilityEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Breadcrumbs are stored as JSON and read as JSON, never written into a page: keep them readable.
    private static readonly JsonSerializerOptions BreadcrumbJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IEndpointRouteBuilder MapWarpClientObservability(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var options = app.ServiceProvider.GetService<IOptions<WarpClientObservabilityOptions>>()?.Value
            ?? throw new InvalidOperationException(
                "MapWarpClientObservability() requires AddClientObservability() to have been called inside the "
                + "AddWarp<TContext>() configuration lambda.");

        var path = options.IngestPath;

        app.MapPost(path, (Delegate)IngestAsync).AllowAnonymous();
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

    private static IResult Preflight(HttpContext ctx)
    {
        var options = ctx.RequestServices.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;
        ApplyCors(ctx, options);
        ctx.Response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
        ctx.Response.Headers.AccessControlAllowHeaders = "content-type, x-warp-key";

        return Results.NoContent();
    }

    private static async Task<IResult> IngestAsync(HttpContext ctx)
    {
        var options = ctx.RequestServices.GetRequiredService<IOptions<WarpClientObservabilityOptions>>().Value;

        // Ingest disabled unless at least one DSN key is configured (safe default).
        if (options.IngestKeys.Count == 0)
        {
            return Results.NotFound();
        }

        // Origin allowlist. A missing Origin is a non-browser/same-origin caller; a same-origin request
        // (Origin == this server's scheme://host) needs no CORS grant. Cross-origin must be allowlisted.
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin)
            && !string.Equals(origin, $"{ctx.Request.Scheme}://{ctx.Request.Host}", StringComparison.OrdinalIgnoreCase)
            && !options.AllowedOrigins.Contains(origin))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        ApplyCors(ctx, options);

        // Rate-limit per CALLER IP, BEFORE the body read/parse — the DSN key is public (shipped in the bundle),
        // so keying on it lets any holder exhaust the shared budget; the IP is the meaningful abuse dimension.
        // Checking here (one token per request) bounds floods of bad-key / empty / oversized posts cheaply.
        var limiter = ctx.RequestServices.GetRequiredService<ClientIngestRateLimiter>();
        var rateKey = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!limiter.TryAcquire(rateKey, 1))
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (ctx.Request.ContentLength is long declared && declared > options.MaxIngestBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadCappedAsync(ctx.Request.Body, options.MaxIngestBytes, ctx.RequestAborted);
        if (body is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        ClientIngestEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ClientIngestEnvelope>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        // DSN key → trusted application (never client-declared). Header wins; body is the sendBeacon fallback.
        var key = ctx.Request.Headers["x-warp-key"].ToString();
        if (string.IsNullOrEmpty(key))
        {
            key = ReadString(envelope?.Key) ?? string.Empty;
        }

        if (string.IsNullOrEmpty(key) || !options.IngestKeys.TryGetValue(key, out var application))
        {
            return Results.Unauthorized();
        }

        var events = envelope?.Events;
        if (events is null || events.Count == 0)
        {
            return Results.NoContent();
        }

        var session = ReadString(envelope!.Session);
        var release = ReadString(envelope.Release);

        var recorder = ctx.RequestServices.GetService<IClientEventRecorder>();
        var time = ctx.RequestServices.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow().UtcDateTime;

        var remoteIp = options.CaptureRemoteIp ? ctx.Connection.RemoteIpAddress?.ToString() : null;
        var userAgent = options.CaptureUserAgent ? ctx.Request.Headers.UserAgent.ToString() : null;

        var accepted = Math.Min(events.Count, options.MaxEventsPerBatch);

        // All events first: a secret in the URL of one can be in the message of another.
        var read = events.Take(accepted).Select(ReadEvent).ToList();
        var urls = options.UrlRedactor.ForUrls(read.SelectMany(UrlsOf));

        // The same for every event, so redacted once.
        var batch = new BatchContext(
            application,
            Truncate(urls.RedactText(session), 128),
            Truncate(urls.RedactText(release), 128),
            remoteIp,
            Truncate(urls.RedactText(userAgent), 1024),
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
            Name = Truncate(urls.RedactText(evt.Name), 512),
            Level = Truncate(urls.RedactText(evt.Level), 32),
            Message = Truncate(urls.RedactText(evt.Message), max),
            Stack = Truncate(urls.RedactText(evt.Stack), max),
            Value = evt.Value,
            Url = Truncate(urls.RedactUrl(evt.Url), 2048),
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

    private static void ApplyCors(HttpContext ctx, WarpClientObservabilityOptions options)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && options.AllowedOrigins.Contains(origin))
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
