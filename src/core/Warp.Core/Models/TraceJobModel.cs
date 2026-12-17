using Warp.Core.Enums;

namespace Warp.Core.Models;

public sealed class TraceJobModel
{
    public Guid Id { get; set; }

    public JobKind Kind { get; set; }

    public string? Type { get; set; }

    public string? HandlerType { get; set; }

    public State CurrentState { get; set; }

    public Guid? ParentJobId { get; set; }

    public Guid? SpawnedByJobId { get; set; }

    public DateTime CreateTime { get; set; }

    /// <summary>The broker queue a bridge listener received this job from (#441); the graph draws it before the job.</summary>
    public JobBridgeSourceModel? BridgeSource { get; set; }

    /// <summary>The broker queue or topic this send job sent to (#441); the graph draws it after the job.</summary>
    public JobBridgeTargetModel? BridgeTarget { get; set; }
}
