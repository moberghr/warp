using Cronos;

namespace Warp.Core.Helper;

/// <summary>
/// The one place a recurring job's cron expression is parsed: 5 parts is the standard format,
/// 6 parts adds a leading seconds field. Every site that registers or schedules a recurring job
/// goes through it, so a 6-part expression accepted at registration is also parsed as 6 parts.
/// </summary>
internal static class WarpCron
{
    private static readonly char[] SplitChars = [' ', '\t'];

    public static CronExpression Parse(string cronExpression)
    {
        ArgumentNullException.ThrowIfNull(cronExpression);

        var parts = cronExpression.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length switch
        {
            5 => CronExpression.Parse(cronExpression, CronFormat.Standard),
            6 => CronExpression.Parse(cronExpression, CronFormat.IncludeSeconds),
            _ => throw new CronFormatException(
                $"Wrong number of parts in the `{cronExpression}` cron expression, you can only use 5 or 6 (with seconds) part-based expressions."),
        };
    }
}
