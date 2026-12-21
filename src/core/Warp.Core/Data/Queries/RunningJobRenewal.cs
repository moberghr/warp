namespace Warp.Core.Data.Queries;

/// <summary>What one keep-alive renewal found (<see cref="IWarpSqlQueries{TContext}.RenewRunningJobsAndReportAsync"/>): the jobs to cancel, and the jobs whose row is no longer the run's, or null when the provider cannot tell.</summary>
/// <param name="Cancellations">The renewed jobs whose cancellation was requested, each with the mode asked of it.</param>
/// <param name="NotRenewed">The jobs it was given and did not renew (the row has left <c>Processing</c> or is held by another run); null when the provider cannot tell.</param>
public sealed record RunningJobRenewal(IReadOnlyCollection<RunningJobCancellation> Cancellations, IReadOnlyCollection<Guid>? NotRenewed);
