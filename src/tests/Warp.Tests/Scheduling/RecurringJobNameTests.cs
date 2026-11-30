using Shouldly;
using Warp.Core;

namespace Warp.Tests.Scheduling;

/// <summary>
/// NoDb coverage for <see cref="RecurringJobName.Normalize"/>, the identity every recurring-job command and
/// the definition's lock name are keyed on.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class RecurringJobNameTests
{
    [TimedFact]
    public void Normalize_Null_ThrowsArgumentNullException()
    {
        Should.Throw<ArgumentNullException>(() => RecurringJobName.Normalize(null!));
    }

    [TimedFact]
    public void Normalize_ExactlyTheMaximumLength_IsAccepted()
    {
        var name = new string('a', RecurringJobName.MaxNameLength);

        RecurringJobName.Normalize(name).ShouldBe(name);
    }

    [TimedFact]
    public void Normalize_OneOverTheMaximumLength_Throws()
    {
        Should.Throw<ArgumentException>(() => RecurringJobName.Normalize(new string('a', RecurringJobName.MaxNameLength + 1)))
            .ParamName.ShouldBe("name");
    }
}
