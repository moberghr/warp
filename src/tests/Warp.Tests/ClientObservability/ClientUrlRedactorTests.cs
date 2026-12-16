using System.Text.Json;
using Shouldly;
using Warp.Core.ClientObservability;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// NoDb coverage for the URL patterns (§8.27). The matching cases live in <c>client-url-cases.json</c> because the
/// browser script's tests (<c>src/ui/src/clientScript.test.ts</c>) run the same ones against client.js: the two
/// sides must redact alike.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class ClientUrlRedactorTests
{
    private static readonly UrlCases Cases = JsonSerializer.Deserialize<UrlCases>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ClientObservability", "client-url-cases.json")),
        JsonSerializerOptions.Web)!;

    public static TheoryData<string, string, string> Urls => ToTheoryData(Cases.UrlInputs);

    public static TheoryData<string, string, string> Texts => ToTheoryData(Cases.TextInputs);

    [Theory]
    [MemberData(nameof(Urls))]
    public void RedactUrl_SharedCase_GivesTheExpectedValue(string name, string input, string expected)
        => Redactor(Cases.Patterns).RedactUrl(input).ShouldBe(expected, name);

    [Theory]
    [MemberData(nameof(Texts))]
    public void RedactText_SharedCase_GivesTheExpectedValue(string name, string input, string expected)
        => Redactor(Cases.Patterns).RedactText(input).ShouldBe(expected, name);

    [Fact]
    public void Rules_AreTheOnesTheBrowserTestsRun()
    {
        var rules = Redactor(Cases.Patterns).Rules
            .Select(x => new UrlRule(x.Template, x.Expression))
            .ToList();

        // Changed the matching? Copy the new expressions into client-url-cases.json, so the browser tests run them.
        rules.ShouldBe(Cases.Rules);
    }

    [Theory]
    [InlineData("success/{key}")] // no leading slash
    [InlineData("https://shop.example/success/{key}")]
    [InlineData("/success")] // nothing to redact
    [InlineData("/")]
    [InlineData("/{key}")] // would match every path
    [InlineData("/{**rest}")]
    [InlineData("/success/{key:guid}")] // constraint
    [InlineData("/success/{key?}")] // optional
    [InlineData("/success/{key=1}")] // default value
    [InlineData("/success/{*rest}")]
    [InlineData("/success/{}")]
    [InlineData("/success/{**}")]
    [InlineData("/success/{**rest}/print")] // catch-all not last
    [InlineData("/success/order-{key}")] // parameter inside a segment
    [InlineData("/success/{key}.pdf")]
    [InlineData("/success/*")]
    [InlineData("/success//{key}")]
    [InlineData("/success/{key}?x={x}")]
    [InlineData("/success page/{key}")]
    public void RedactUrl_InvalidPattern_ThrowsAtRegistration(string pattern)
    {
        var error = Should.Throw<ArgumentException>(() => new WarpClientObservabilityOptions().RedactUrl(pattern));

        error.Message.ShouldContain(pattern);
    }

    [Theory]
    [InlineData('a')]
    [InlineData('é')]
    public void RedactUrl_VeryLongPattern_ThrowsArgumentException(char character)
    {
        var longest = "/" + new string(character, 249) + "/{key}";

        // The longest one accepted still compiles; a longer one would reach the engine's own limit.
        new WarpClientObservabilityOptions().RedactUrl(longest).UrlRedactor.Rules.ShouldHaveSingleItem();
        Should.Throw<ArgumentException>(() => new WarpClientObservabilityOptions().RedactUrl("/" + new string(character, 1000) + "/{key}"));
    }

    [Fact]
    public void Rule_HostSetsADefaultRegexTimeout_IsNotTakenOver()
        => Redactor(["/success/{key}"]).Rules[0].Regex.MatchTimeout.ShouldBe(System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);

    [Fact]
    public void RedactUrl_SamePatternTwice_IsRegisteredOnce()
    {
        var options = new WarpClientObservabilityOptions()
            .RedactUrl("/success/{key}")
            .RedactUrl("/success/{key}/");

        options.UrlRedactor.Rules.ShouldHaveSingleItem().Template.ShouldBe("/success/{key}");
    }

    [Fact]
    public void RedactText_WithoutPatterns_ReturnsTheSameValue()
    {
        var text = "GET /success/SECRET?x=SECRET";

        new ClientUrlRedactor().RedactText(text).ShouldBeSameAs(text);
    }

    [Fact]
    public void RedactText_HasRelativeUrls_MatchesWithoutALeadingSlash()
    {
        var redactor = Redactor(["/success/{key}"]);

        redactor.RedactText("GET success/SECRET -> 200", hasRelativeUrls: true).ShouldBe("GET success/{key} -> 200");
    }

    private static ClientUrlRedactor Redactor(IEnumerable<string> patterns)
    {
        var options = new WarpClientObservabilityOptions();
        foreach (var pattern in patterns)
        {
            options.RedactUrl(pattern);
        }

        return options.UrlRedactor;
    }

    private static TheoryData<string, string, string> ToTheoryData(IEnumerable<UrlCase> cases)
    {
        var data = new TheoryData<string, string, string>();
        foreach (var item in cases)
        {
            data.Add(item.Name, item.Input, item.Expected);
        }

        return data;
    }

    private sealed record UrlCases(List<string> Patterns, List<UrlRule> Rules, List<UrlCase> UrlInputs, List<UrlCase> TextInputs);

    private sealed record UrlRule(string Template, string Expression);

    private sealed record UrlCase(string Name, string Input, string Expected);
}
