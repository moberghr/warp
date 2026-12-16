using System.Text.Json;

namespace Warp.Http.ClientObservability;

/// <summary>
/// Wire contract for a batch POSTed to the client ingest endpoint (§8.27). Deserialised with the ASP.NET web defaults (camelCase,
/// case-insensitive).
/// </summary>
internal sealed class ClientIngestBatch
{
    /// <summary>The DSN key when sent in the body (a <c>sendBeacon</c> caller cannot set the <c>x-warp-key</c> header). The header takes precedence when both are present.</summary>
#pragma warning disable S1133 // Kept until the next major version: hosts with keys configured keep working.
    [Obsolete("Ingest keys are no longer needed: send App, or nothing to be listed under the page's origin. A configured key still works until keys are removed in a later major version.")]
#pragma warning restore S1133
    public string? Key { get; set; }

    /// <summary>The application the page names itself as (<c>data-app</c>). Without it the events are stored under the page's origin.</summary>
    public string? App { get; set; }

    public string? Session { get; set; }

    public string? Release { get; set; }

    public List<ClientIngestEvent>? Events { get; set; }
}

/// <summary>One event in a client ingest batch. <c>type</c> is error|vital|log|event; <c>ts</c> is unix-ms.</summary>
internal sealed class ClientIngestEvent
{
    public string? Type { get; set; }

    public string? Name { get; set; }

    public string? Level { get; set; }

    public string? Message { get; set; }

    public string? Stack { get; set; }

    public double? Value { get; set; }

    public string? Url { get; set; }

    /// <summary>W3C trace id (32-hex, no hyphens) the browser propagated for a request event, or for an error the one of the failed request just before it; parsed to a Guid server-side to join the server trace.</summary>
    public string? TraceId { get; set; }

    public long? Ts { get; set; }

    public JsonElement? Props { get; set; }

    public JsonElement? Breadcrumbs { get; set; }
}
