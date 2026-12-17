namespace Warp.Core.Models;

public sealed class BulkJobRequest
{
    public Guid[] JobIds { get; set; } = [];
}
