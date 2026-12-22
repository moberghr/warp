namespace Warp.FaultSuite;

/// <summary>
/// The application's own row in the outbox scenario: saved in the same transaction that stages its job, so the job
/// must exist exactly when this row does.
/// </summary>
public sealed class FaultOrder
{
    public Guid Id { get; set; }

    public Guid JobId { get; set; }
}
