using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;

namespace Warp.Core.Webhooks;

/// <summary>
/// The endpoint a delivery is grouped under: its <see cref="WebhookDelivery.GroupName"/>, or for a delivery sent without
/// one its URL as reads show it (<see cref="WebhookReadRedaction.MaskUrl"/>). Reads, filters and group actions all use
/// this key, so the stored URL never leaves the service; a key is turned back into stored URLs on the server.
/// </summary>
internal static class WebhookEndpointKey
{
    internal static string For(string? groupName, string url) => groupName ?? WebhookReadRedaction.MaskUrl(url);

    // The stored URLs of deliveries without a group whose masked form is the key. Read as the distinct URLs of those
    // deliveries and compared in memory: masking has no SQL translation, and no column holds the masked form.
    internal static async Task<List<string>> UrlsForAsync(IQueryable<WebhookDelivery> deliveries, string key, CancellationToken ct)
    {
        var urls = await deliveries
            .Where(x => x.GroupName == null)
            .Select(x => x.Url)
            .Distinct()
            .ToListAsync(ct);

        return [.. urls.Where(x => string.Equals(WebhookReadRedaction.MaskUrl(x), key, StringComparison.Ordinal))];
    }

    internal static IQueryable<WebhookDelivery> Matching(IQueryable<WebhookDelivery> deliveries, string key, List<string> urls)
        => deliveries.Where(x => x.GroupName == key || (x.GroupName == null && urls.Contains(x.Url)));
}
