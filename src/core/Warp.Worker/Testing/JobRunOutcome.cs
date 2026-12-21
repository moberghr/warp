using Warp.Core.Enums;

namespace Warp.Worker.Testing;

/// <summary>How one attempt run by <see cref="IWarpJobRunner"/> left its job.</summary>
/// <param name="JobId">The job that ran.</param>
/// <param name="State">The job's state once the attempt's outcome was committed.</param>
public sealed record JobRunOutcome(Guid JobId, State State);
