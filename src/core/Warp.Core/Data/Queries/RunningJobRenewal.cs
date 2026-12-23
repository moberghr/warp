namespace Warp.Core.Data.Queries;

/// <summary>What one keep-alive renewal found (<see cref="IWarpSqlQueries{TContext}.RenewRunningJobsAndReportAsync"/>): the jobs to cancel, and the runs whose row is no longer theirs.</summary>
/// <param name="Cancellations">The renewed jobs whose cancellation was requested, each with the mode asked of it.</param>
/// <param name="NotRenewedRuns">
/// The runs it was given and did not renew (the row has left <c>Processing</c> or is held by another run), told apart by
/// their run id, so that of two runs of one job only the one no longer holding the row is named. Only
/// <see cref="JobRunOwner.JobId"/> and <see cref="JobRunOwner.RunId"/> of a run named here are read: a run is matched to
/// the runs sent by that pair.
/// </param>
public sealed record RunningJobRenewal(IReadOnlyCollection<RunningJobCancellation> Cancellations, IReadOnlyCollection<JobRunOwner> NotRenewedRuns);
