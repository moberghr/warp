namespace Warp.Worker.Services;

/// <summary>
/// A Warp task that drains a bounded slice per run and knows, once <see cref="IServerTask.ExecuteAsync"/> has returned
/// a message, whether more is known to wait. The scheduler reruns such a task at once only when it does: a run that
/// emptied what it drains reports its work (logged, recorded) and waits for its next due time, so a steady trickle of
/// new rows does not keep it running back to back, folding a few rows a run (rule 6.2.1). Internal, beside
/// <see cref="IServerTask.RerunImmediately"/>, so the public contract does not change; a task without it reruns
/// after every run that returned a message, as before.
/// </summary>
internal interface IReportsBacklog
{
    /// <summary>True when the last run stopped at its cap with its last batch full, so more rows wait.</summary>
    bool BacklogRemains { get; }
}
