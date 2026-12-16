using System.Text.Json;

namespace Warp.Http.ClientObservability;

/// <summary>
/// A <see cref="ClientIngestBatch"/> whose parts are not read yet, so that one the endpoint cannot read costs that
/// part only: a wrong-typed field, or half a surrogate pair, which a browser sends when a script cut an emoji.
/// </summary>
internal sealed class ClientIngestEnvelope
{
    public JsonElement? Key { get; set; }

    public JsonElement? App { get; set; }

    public JsonElement? Session { get; set; }

    public JsonElement? Release { get; set; }

    public List<JsonElement>? Events { get; set; }
}
