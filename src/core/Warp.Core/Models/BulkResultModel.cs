namespace Warp.Core.Models;

public sealed class BulkResultModel
{
    public int Succeeded { get; set; }

    public int Skipped { get; set; }
}
