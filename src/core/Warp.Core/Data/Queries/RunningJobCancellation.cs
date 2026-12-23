using System.Runtime.InteropServices;
using Warp.Core.Enums;

namespace Warp.Core.Data.Queries;

/// <summary>
/// A running job whose cancellation was requested, as the keep-alive renewal read it
/// (<see cref="IWarpSqlQueries{TContext}.RenewRunningJobsAndReportAsync"/>): the job, and what was asked of it.
/// </summary>
/// <param name="JobId">The job.</param>
/// <param name="Mode">
/// The requested mode, never <see cref="CancellationMode.None"/>: <see cref="CancellationMode.Graceful"/> for a
/// delete, <see cref="CancellationMode.GracefulFail"/> for a cancel.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct RunningJobCancellation(Guid JobId, CancellationMode Mode);
