using Warp.FaultSuite.Ledger;

namespace Warp.FaultSuite.Scenarios;

/// <summary>
/// The parents a trial accepted and the child jobs its fault could reach. Every child job under the parents is
/// checked by the job rules: one the fault could reach (in <paramref name="Faulted"/>, or with an attempt on a
/// process that died) may be recovered and run again, any other must run exactly once. Each must end
/// <paramref name="ChildState"/>.
/// </summary>
public sealed record ParentPlan(IReadOnlyList<ExpectedParent> Parents, IReadOnlySet<Guid> Faulted, Warp.Core.Enums.State ChildState = Warp.Core.Enums.State.Completed);
