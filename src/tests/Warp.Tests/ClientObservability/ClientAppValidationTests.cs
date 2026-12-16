using Shouldly;
using Warp.Core.ClientObservability;

namespace Warp.Tests.ClientObservability;

[Trait("Category", "NoDb")]
public sealed class ClientAppValidationTests
{
    [TimedFact]
    public void GenerateKey_IsPrefixedLowercaseAndDifferentEachTime()
    {
        var key = ClientAppValidation.GenerateKey();

        key.ShouldMatch("^warp_pk_[0-9a-f]{32}$");
        ClientAppValidation.GenerateKey().ShouldNotBe(key);
    }

    [TimedFact]
    public void LoggedKey_KeepsOnlyTheStart()
        => ClientAppValidation.LoggedKey("warp_pk_0123456789abcdef").ShouldBe("warp_pk_0123");

    [TimedTheory]
    [InlineData("https://shop.example.com", "https://shop.example.com")]
    [InlineData(" HTTPS://Shop.Example.com:443/ ", "https://shop.example.com")]
    [InlineData("http://localhost:5173", "http://localhost:5173")]
    [InlineData("http://[::1]:5173", "http://[::1]:5173")]
    [InlineData("https://tržnica.example", "https://xn--trnica-4pb.example")]
    public void TryNormalizeOrigins_Origin_BecomesWhatABrowserSends(string value, string expected)
    {
        ClientAppValidation.TryNormalizeOrigins([value], out var origins, out var error).ShouldBeTrue(error);

        origins.ShouldBe([expected]);
    }

    [TimedTheory]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("shop.example.com")]
    [InlineData("https://shop.example.com/path")]
    [InlineData("https://shop.example.com/?a=b")]
    [InlineData("https://shop.example.com/#top")]
    [InlineData("https://user@shop.example.com")]
    [InlineData("ftp://shop.example.com")]
    [InlineData("null")]
    public void TryNormalizeOrigins_NotAnOrigin_IsRefused(string value)
    {
        ClientAppValidation.TryNormalizeOrigins(["https://ok.example.com", value], out var origins, out var error).ShouldBeFalse();

        origins.ShouldBeEmpty();
        error!.ShouldContain(value);
    }

    [TimedFact]
    public void TryNormalizeOrigins_BlankAndRepeated_AreSkipped()
    {
        ClientAppValidation.TryNormalizeOrigins(["https://a.test", string.Empty, "https://A.test/", null], out var origins, out _).ShouldBeTrue();

        origins.ShouldBe(["https://a.test"]);
    }

    [TimedTheory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("https://api.example.com/warp/ingest/", "https://api.example.com/warp/ingest")]
    [InlineData("https://api.example.com/warp/ingest/client.js", "https://api.example.com/warp/ingest")]
    public void TryNormalizeIngestUrl_Valid_IsTheEndpoint(string? value, string? expected)
    {
        ClientAppValidation.TryNormalizeIngestUrl(value, out var url, out var error).ShouldBeTrue(error);

        url.ShouldBe(expected);
    }

    [TimedTheory]
    [InlineData("/warp/ingest")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://api.example.com/warp/ingest?x=1")]
    public void TryNormalizeIngestUrl_NotAFullHttpUrl_IsRefused(string value)
        => ClientAppValidation.TryNormalizeIngestUrl(value, out _, out _).ShouldBeFalse();

    [TimedFact]
    public void TryNormalizeIngestUrl_Quotes_CannotLeaveTheSnippetsAttribute()
    {
        ClientAppValidation.TryNormalizeIngestUrl("https://api.example.com/a\"><script>", out var url, out _).ShouldBeTrue();

        url!.ShouldNotContain("\"");
        url!.ShouldNotContain("<");
    }
}
