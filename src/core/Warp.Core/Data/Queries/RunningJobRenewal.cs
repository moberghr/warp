namespace Warp.Core.Data.Queries;

/// <summary>What one keep-alive renewal found (<see cref="IWarpSqlQueries{TContext}.RenewRunningJobsAndReportAsync"/>): the jobs to cancel, and the jobs whose row is no longer the run's, or null when the provider cannot tell.</summary>
/// <param name="Cancellations">The renewed jobs whose cancellation was requested, each with the mode asked of it.</param>
/// <param name="NotRenewed">The jobs it was given none of whose runs it renewed (the row has left <c>Processing</c> or is held by another run); null when the provider cannot tell. A job of which one run was renewed is not named: see <see cref="NotRenewedRuns"/>.</param>
public sealed record RunningJobRenewal(IReadOnlyCollection<RunningJobCancellation> Cancellations, IReadOnlyCollection<Guid>? NotRenewed)
{
    /// <summary>
    /// The runs it was given and did not renew, told apart by their run id, so that of two runs of one job only the one
    /// no longer holding the row is named; null when the provider cannot tell, and then <see cref="NotRenewed"/> is read.
    /// Only <see cref="JobRunOwner.JobId"/> and <see cref="JobRunOwner.RunId"/> of a run named here are read: a run is
    /// matched to the runs sent by that pair.
    /// </summary>
    public IReadOnlyCollection<JobRunOwner>? NotRenewedRuns { get; init; }
}
