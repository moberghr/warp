using Cronos;
using Shouldly;
using Warp.Core.Helper;

namespace Warp.Tests.Scheduling;

[Trait("Category", "NoDb")]
public class WarpCronTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 10, DateTimeKind.Utc);

    [TimedFact]
    public void Parse_SixParts_ReadsTheLeadingFieldAsSeconds()
    {
        var cron = WarpCron.Parse("*/30 * * * * *");

        cron.GetNextOccurrence(Now).ShouldBe(new DateTime(2026, 11, 30, 12, 0, 30, DateTimeKind.Utc));
    }

    [TimedFact]
    public void Parse_FiveParts_ReadsTheLeadingFieldAsMinutes()
    {
        var cron = WarpCron.Parse("*/30 * * * *");

        cron.GetNextOccurrence(Now).ShouldBe(new DateTime(2026, 11, 30, 12, 30, 0, DateTimeKind.Utc));
    }

    [TimedFact]
    public void Parse_SixPartsSeparatedByTabsAndRepeatedSpaces_ReadsTheLeadingFieldAsSeconds()
    {
        var cron = WarpCron.Parse("15\t*  * * * *");

        cron.GetNextOccurrence(Now).ShouldBe(new DateTime(2026, 11, 30, 12, 0, 15, DateTimeKind.Utc));
    }

    [TimedTheory]
    [InlineData("* * * *")]
    [InlineData("* * * * * * *")]
    [InlineData("")]
    public void Parse_WrongNumberOfParts_ThrowsCronFormatException(string expression)
    {
        Should.Throw<CronFormatException>(() => WarpCron.Parse(expression));
    }

    [TimedFact]
    public void Parse_Null_ThrowsArgumentNullException()
    {
        Should.Throw<ArgumentNullException>(() => WarpCron.Parse(null!));
    }
}
