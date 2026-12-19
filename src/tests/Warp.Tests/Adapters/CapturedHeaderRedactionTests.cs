using Shouldly;
using Warp.Core.Adapters;

namespace Warp.Tests.Adapters;

[Trait("Category", "NoDb")]
public class CapturedHeaderRedactionTests
{
    [TimedTheory]
    [InlineData("X-Auth-Token")]
    [InlineData("api-key")]
    [InlineData("PRIVATE-TOKEN")]
    [InlineData("X-Amz-Security-Token")]
    [InlineData("X-Client-Secret")]
    [InlineData("X-Hub-Signature-256")]
    [InlineData("X-Upstream-Credential")]
    [InlineData("X-Password")]
    public void Hides_NameContainsARedactedPart_True(string name)
        => CapturedHeaderRedaction.Hides(name, Names(), CapturedHeaderRedaction.DefaultNameParts).ShouldBeTrue();

    [TimedTheory]
    [InlineData("Accept")]
    [InlineData("Content-Type")]
    [InlineData("X-Request-Id")]
    public void Hides_NameWithoutAPartNotInTheSet_False(string name)
        => CapturedHeaderRedaction.Hides(name, Names(), CapturedHeaderRedaction.DefaultNameParts).ShouldBeFalse();

    [TimedFact]
    public void Hides_NameInTheSet_True()
        => CapturedHeaderRedaction.Hides("x-tenant", Names("X-Tenant"), []).ShouldBeTrue();

    [TimedFact]
    public void Redact_ResponseHeaders_MasksNamePartsAndKeepsOthers()
    {
        var headers = new[]
        {
            new KeyValuePair<string, IEnumerable<string>>("Set-Cookie", ["a=1", "b=2"]),
            new KeyValuePair<string, IEnumerable<string>>("X-Session-Token", ["value"]),
            new KeyValuePair<string, IEnumerable<string>>("Content-Type", ["application/json"]),
        };

        var result = CapturedHeaderRedaction.Redact(headers, Names(), CapturedHeaderRedaction.DefaultNameParts, 4096);

        result.ShouldBe("Set-Cookie: ***\nX-Session-Token: ***\nContent-Type: application/json");
    }

    [TimedFact]
    public void Hides_NoPartsGiven_OnlyNamesInTheSet()
        => CapturedHeaderRedaction.Hides("X-Auth-Token", Names("Authorization"), []).ShouldBeFalse();

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);
}
