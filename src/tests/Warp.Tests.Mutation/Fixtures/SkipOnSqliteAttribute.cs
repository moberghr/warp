using System.Reflection;
using Xunit.v3;

namespace Warp.Tests.Mutation.Fixtures;

/// <summary>
/// Skips the named inherited test methods on a SQLite runner. A runner inherits every
/// <c>[Fact]</c>/<c>[Theory]</c> of its base, so this is how a base that is mostly
/// SQLite-compatible keeps its runner while the few tests that reach provider-specific raw SQL
/// (claim, row-lock, <c>UPDLOCK</c>/<c>FOR UPDATE</c> shapes) are skipped. Name methods with
/// <c>nameof(Base.Method)</c> so a rename breaks the build instead of silently un-skipping.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class SkipOnSqliteAttribute(string reason, params string[] methods) : BeforeAfterTestAttribute
{
    public string Reason { get; } = reason;

    public IReadOnlyCollection<string> Methods { get; } = methods;

    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (Methods.Contains(methodUnderTest.Name, StringComparer.Ordinal))
        {
            Assert.Skip($"SQLite: {Reason}");
        }
    }
}
