using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Core.Webhooks;

namespace Warp.Tests.Webhooks;

/// <summary>
/// What a read of a stored delivery hides: the header names in <c>RedactedHeaders</c>, any header whose name contains
/// one of <c>RedactedHeaderNameParts</c>, and the user-info, query and fragment of the receiver URL. The database side
/// (the detail read and the dashboard route) is <c>WebhookDeliveryPersistenceTestsBase</c> / <c>WebhookEndpointTestsBase</c>.
/// </summary>
[Trait("Category", "NoDb")]
public class WebhookReadRedactionTests
{
    [TimedTheory]
    [InlineData("Authorization")]
    [InlineData("proxy-authorization")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("X-API-KEY")]
    public void RedactHeaders_DefaultName_ShowsTheMask(string name)
    {
        var shown = Headers(WebhookReadRedaction.Default.RedactHeaders(Json((name, "value-123"), ("Content-Type", "application/json"))));

        shown[name].ShouldBe("***");
        shown["Content-Type"].ShouldBe("application/json");
    }

    [TimedTheory]
    [InlineData("X-Auth-Token")]
    [InlineData("Api-Key")]
    [InlineData("X-Webhook-Secret")]
    [InlineData("Ocp-Apim-Subscription-Key")]
    [InlineData("X-Amz-Security-Token")]
    [InlineData("X-Hub-Signature-256")]
    [InlineData("X-User-Password")]
    [InlineData("X-Client-Credential")]
    [InlineData("X-Session-Cookie")]
    [InlineData("X-Upstream-AUTHORIZATION")]
    public void RedactHeaders_NameContainingADefaultPart_ShowsTheMask(string name)
    {
        var shown = Headers(WebhookReadRedaction.Default.RedactHeaders(Json((name, "value-123"))));

        shown[name].ShouldBe("***");
    }

    [TimedTheory]
    [InlineData("Content-Type")]
    [InlineData("X-Trace")]
    [InlineData("X-Request-Id")]
    [InlineData("X-Tenant")]
    public void RedactHeaders_OrdinaryHeader_ShowsTheStoredValue(string name)
    {
        var shown = Headers(WebhookReadRedaction.Default.RedactHeaders(Json((name, "value-123"))));

        shown[name].ShouldBe("value-123");
    }

    [TimedFact]
    public void RedactHeaders_HiddenValue_ShowsNoPartOfIt()
    {
        var json = WebhookReadRedaction.Default.RedactHeaders(Json(("X-Auth-Token", "abcdefgh-ijklmnop")));

        json.ShouldNotBeNull();
        json.ShouldNotContain("abcd");
        json.ShouldNotContain("mnop");
    }

    [TimedFact]
    public void RedactHeaders_MalformedBlob_ShowsNothing()
        => WebhookReadRedaction.Default.RedactHeaders("{\"Authorization\":").ShouldBeNull();

    [TimedFact]
    public void AddWebhooks_NothingSet_HidesTheDefaults()
    {
        var redaction = Resolve(x => x.AddWebhooks());

        redaction.Hides("Authorization").ShouldBeTrue();
        redaction.Hides("X-Auth-Token").ShouldBeTrue();
        redaction.Hides("X-Trace").ShouldBeFalse();
    }

    [TimedFact]
    public void AddWebhooks_AddedName_IsHiddenBesideTheDefaults()
    {
        var redaction = Resolve(x => x.AddWebhooks(w => w.RedactedHeaders.Add("X-Tenant-Ref")));

        redaction.Hides("x-tenant-ref").ShouldBeTrue();
        redaction.Hides("Authorization").ShouldBeTrue();
        redaction.Hides("X-Auth-Token").ShouldBeTrue();
    }

    [TimedFact]
    public void AddWebhooks_AddedNamePart_HidesEveryNameContainingIt()
    {
        var redaction = Resolve(x => x.AddWebhooks(w => w.RedactedHeaderNameParts.Add("tenant")));

        redaction.Hides("X-Tenant-Ref").ShouldBeTrue();
        redaction.Hides("X-Auth-Token").ShouldBeTrue();
    }

    [TimedFact]
    public void AddWebhooks_ClearedAndReplacedLists_HideOnlyTheNewEntries()
    {
        var redaction = Resolve(x => x.AddWebhooks(w =>
        {
            w.RedactedHeaders.Clear();
            w.RedactedHeaders.Add("X-Only");
            w.RedactedHeaderNameParts.Clear();
        }));

        redaction.Hides("X-Only").ShouldBeTrue();
        redaction.Hides("Authorization").ShouldBeFalse();
        redaction.Hides("X-Auth-Token").ShouldBeFalse();
    }

    [TimedFact]
    public void AddWebhooks_LaterCallThatLeavesTheListsAlone_KeepsTheEarlierLists()
    {
        var redaction = Resolve(x =>
        {
            x.AddWebhooks(w => w.RedactedHeaders.Add("X-Tenant-Ref"));
            x.AddWebhooks(w => w.TrackEndpointHealth = true);
        });

        redaction.Hides("X-Tenant-Ref").ShouldBeTrue();
    }

    [TimedTheory]
    [InlineData("")]
    [InlineData(" ")]
    public void AddWebhooks_BlankEntry_Throws(string entry)
    {
        var services = NewServices();

        Should.Throw<InvalidOperationException>(() => services.AddWarp<TestContext>(x => x.AddWebhooks(w => w.RedactedHeaderNameParts.Add(entry))))
            .Message.ShouldContain("RedactedHeaderNameParts");
    }

    [TimedTheory]
    [InlineData("https://example.test/hook", "https://example.test/hook")]
    [InlineData("https://example.test/hooks/T000/B000?token=abc123", "https://example.test/hooks/T000/B000?***")]
    [InlineData("https://user:pass@example.test/hook", "https://***@example.test/hook")]
    [InlineData("https://user@example.test:8443/hook?sig=x#frag", "https://***@example.test:8443/hook?***#***")]
    [InlineData("http://example.test", "http://example.test/")]
    [InlineData("not a url", "***")]
    public void MaskUrl_StoredUrl_KeepsSchemeHostAndPathOnly(string url, string expected)
        => WebhookReadRedaction.MaskUrl(url).ShouldBe(expected);

    private static string Json(params (string Name, string Value)[] headers)
        => JsonSerializer.Serialize(headers.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    private static Dictionary<string, string> Headers(string? json)
        => JsonSerializer.Deserialize<Dictionary<string, string>>(json.ShouldNotBeNull()).ShouldNotBeNull();

    private static WebhookReadRedaction Resolve(Action<WarpBuilder<TestContext>> configure)
    {
        var services = NewServices();
        services.AddWarp<TestContext>(configure);

        return services.BuildServiceProvider().GetRequiredService<IOptions<WebhookReadRedaction>>().Value;
    }

    private static ServiceCollection NewServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestContext>(o => o.UseInMemoryDatabase($"wr-{Guid.NewGuid():N}"));

        return services;
    }
}
