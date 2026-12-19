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
        => CapturedHeaderRedaction.Hides(name, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).ShouldBeTrue();

    [TimedTheory]
    [InlineData("Accept")]
    [InlineData("Content-Type")]
    [InlineData("X-Request-Id")]
    public void Hides_NameWithoutAPartNotInTheSet_False(string name)
        => CapturedHeaderRedaction.Hides(name, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).ShouldBeFalse();

    [TimedFact]
    public void Hides_NameInTheSet_True()
        => CapturedHeaderRedaction.Hides("x-tenant", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "X-Tenant" }).ShouldBeTrue();

    [TimedFact]
    public void Redact_ResponseHeaders_MasksNamePartsAndKeepsOthers()
    {
        var headers = new[]
        {
            new KeyValuePair<string, IEnumerable<string>>("Set-Cookie", ["a=1", "b=2"]),
            new KeyValuePair<string, IEnumerable<string>>("X-Session-Token", ["value"]),
            new KeyValuePair<string, IEnumerable<string>>("Content-Type", ["application/json"]),
        };

        var result = CapturedHeaderRedaction.Redact(headers, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 4096);

        result.ShouldBe("Set-Cookie: ***\nX-Session-Token: ***\nContent-Type: application/json");
    }
}
