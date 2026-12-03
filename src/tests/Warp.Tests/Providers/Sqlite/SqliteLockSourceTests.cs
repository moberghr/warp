using System.Security.Cryptography;
using System.Text;
using Shouldly;
using Warp.Provider.Sqlite;

namespace Warp.Tests.Providers.Sqlite;

[Trait("Category", "NoDb")]
public sealed class SqliteLockSourceTests
{
    [TimedFact]
    public void FileName_KeyWithATenantIdentifierAndPathCharacters_IsItsSha256InLowerHex()
    {
        const string Key = "warp:rate-limit:tenant/acme@example.com\\..\\x";

        var name = SqliteLockSource.FileName(Key);

        name.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key))));
    }
}
