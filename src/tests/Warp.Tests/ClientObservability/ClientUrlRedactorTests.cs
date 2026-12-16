using System.Diagnostics;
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

    public static TheoryData<string, string, string> WholeUrls => ToTheoryData(Cases.UrlInputs);

    public static TheoryData<string, string, string> Texts => ToTheoryData(Cases.TextInputs);

    public static TheoryData<string, string[], string, string> UrlValues
    {
        get
        {
            var data = new TheoryData<string, string[], string, string>();
            foreach (var item in Cases.ValueInputs)
            {
                data.Add(item.Name, item.Urls, item.Input, item.Expected);
            }

            return data;
        }
    }

    public static TheoryData<string, string, string> LongTexts
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var item in Cases.LongInputs)
            {
                data.Add(item.Name, item.Start, item.Repeat);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(WholeUrls))]
    public void RedactUrl_SharedCase_GivesTheExpectedValue(string name, string input, string expected)
        => Redactor(Cases.Patterns).RedactUrl(input).ShouldBe(expected, name);

    [Theory]
    [MemberData(nameof(Texts))]
    public void RedactText_SharedCase_GivesTheExpectedValue(string name, string input, string expected)
        => Redactor(Cases.Patterns).RedactText(input).ShouldBe(expected, name);

    [Theory]
    [MemberData(nameof(WholeUrls))]
    [MemberData(nameof(Texts))]
    public void RedactText_AlreadyRedacted_ChangesNothing(string name, string input, string expected)
    {
        // The server repeats what the browser did.
        var redactor = Redactor(Cases.Patterns);
        var once = redactor.RedactText(input);

        redactor.RedactText(once).ShouldBe(once, $"{name}: {expected}");
    }

    [Theory]
    [MemberData(nameof(UrlValues))]
    public void ForUrls_SharedCase_ReplacesTheValuesOfTheUrls(string name, string[] urls, string input, string expected)
        => Redactor(Cases.Patterns).ForUrls(urls).RedactText(input).ShouldBe(expected, name);

    [Fact]
    public void ForUrls_VeryManyValues_StopsCollecting()
    {
        var urls = Enumerable.Range(0, 5000).Select(x => $"/success/SECRET-{x:D5}");

        // The cost of a batch is its text times its values, and both are the caller's choice.
        var redaction = Redactor(Cases.Patterns).ForUrls(urls);

        redaction.RedactText("SECRET-00000").ShouldBe("{key}");
        redaction.RedactText("SECRET-04999").ShouldBe("SECRET-04999");
        redaction.RedactText("/success/SECRET-04999").ShouldBe("/success/{key}");
    }

    [Theory]
    [MemberData(nameof(LongTexts))]
    public void RedactText_LongInput_TakesLinearTime(string name, string start, string repeat)
    {
        var redactor = Redactor(Cases.Patterns);
        var text = start + string.Concat(Enumerable.Repeat(repeat, 64 * 1024 / repeat.Length));
        redactor.RedactText(text);

        var watch = Stopwatch.StartNew();
        redactor.RedactText(text);

        // Milliseconds when linear. Anything quadratic in the number of segments takes far longer than this.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1), name);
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
    [InlineData("/success/../{key}")] // a URL has no dot segment left when it is compared
    [InlineData("/a%2Fb/{key}")] // nor a separator inside a segment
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

        new WarpClientObservabilityOptions().RedactUrl(longest).UrlRedactor.Rules.ShouldHaveSingleItem();
        Should.Throw<ArgumentException>(() => new WarpClientObservabilityOptions().RedactUrl("/" + new string(character, 1000) + "/{key}"));
    }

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

    private sealed record UrlCases(List<string> Patterns, List<UrlCase> UrlInputs, List<UrlCase> TextInputs, List<ValueCase> ValueInputs, List<LongInput> LongInputs);

    private sealed record ValueCase(string Name, string[] Urls, string Input, string Expected);

    private sealed record LongInput(string Name, string Start, string Repeat);

    private sealed record UrlCase(string Name, string Input, string Expected);
}
