namespace Warp.Core.Models;

public sealed class StatsHistoryPoint
{
    public DateTime Hour { get; set; }

    public long Succeeded { get; set; }

    public long Failed { get; set; }
}
