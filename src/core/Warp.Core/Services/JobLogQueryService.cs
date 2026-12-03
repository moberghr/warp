using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Models;

namespace Warp.Core.Services;

/// <summary>
/// Reads the <see cref="JobLog"/> rows a handler produces while it runs: its log output and its
/// reported progress.
/// </summary>
/// <remarks>
/// Separate from <see cref="IJobQueryService"/> so adding it does not break hosts that implement or
/// decorate that interface. Both series grow with the job, which is why neither is returned by
/// <see cref="IJobQueryService.GetJobDetailById"/>: output is paged, progress is read per bar.
/// </remarks>
public interface IJobLogQueryService
{
    /// <summary>
    /// One page of the job's handler output, newest first. <c>PageSize</c> is clamped to
    /// 1..<see cref="JobLogQueryService{TContext}.MaxPageSize"/> and a negative <c>Page</c> reads as 0.
    /// </summary>
    Task<PagedSlice<JobLogModel>> GetHandlerLogs(Guid jobId, BaseListRequest request);

    /// <summary>
    /// The current value of each progress bar the job reported, ordered by bar name.
    /// </summary>
    Task<List<JobProgressModel>> GetProgress(Guid jobId);
}

public class JobLogQueryService<TContext> : IJobLogQueryService
    where TContext : DbContext
{
    /// <summary>
    /// Upper bound on one page. The endpoint takes the page size from the query string, and an
    /// unbounded one would return the whole log set this paging exists to avoid.
    /// </summary>
    public const int MaxPageSize = 500;

    /// <summary>
    /// The host's context; handler output and progress are read where the dashboard reads everything else.
    /// </summary>
    private readonly DbContext _context;

    /// <summary>
    /// Initializes a new instance of the <see cref="JobLogQueryService{TContext}"/> class over the host's
    /// <typeparamref name="TContext"/>.
    /// </summary>
    public JobLogQueryService(TContext context)
        : this((DbContext)context)
    {
    }

    // The Warp context (rule 2.14): AddWarp passes IWarpContext.Context, which is not a TContext.
    internal JobLogQueryService(DbContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Served by the (JobId, EventType, Timestamp) index on job_log, scanned backwards. One row past
    /// the page answers "is there an older page" without counting the job's whole output. Id breaks
    /// timestamp ties so Skip/Take is stable; the collector stamps a job's lines strictly increasing,
    /// so ties only arise between rows from different sources.
    /// </remarks>
    public async Task<PagedSlice<JobLogModel>> GetHandlerLogs(Guid jobId, BaseListRequest request)
    {
        var bounded = new BaseListRequest
        {
            Page = Math.Max(0, request.Page),
            PageSize = Math.Clamp(request.PageSize, 1, MaxPageSize),
        };

        return await _context.Set<JobLog>()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == JobLogEventTypes.Log)
            .OrderByDescending(x => x.Timestamp)
            .ThenByDescending(x => x.Id)
            .Select(x =>
                new JobLogModel
                {
                    Id = x.Id,
                    EventType = x.EventType,
                    Timestamp = x.Timestamp,
                    Level = x.Level,
                    Message = x.Message,
                    Exception = x.Exception,
                    DurationMs = x.DurationMs,
                    WorkerId = x.WorkerId,
                })
            .ToPagedSliceAsync(bounded);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The worker appends a row per changed value, so the series grows with the job; only the newest
    /// row per bar is read. Cheap enough for the dashboard to poll while the job is running, which is
    /// why it is not part of the job detail. Grouped on the same coalesced name it returns, so a null
    /// and an empty name cannot come back as two bars both called "".
    /// <para>
    /// One query every provider can translate (SQLite has no APPLY for "first row per group"): a grouped aggregate for
    /// each bar's newest timestamp, joined back to the job's progress rows on the bar's name and that timestamp. The
    /// database matches the names, so a bar is whatever its collation groups: on a case-insensitive one "Render" and
    /// "render" are one bar, returned under the group's name. Two rows of one bar at the same timestamp are told apart
    /// by the higher <see cref="JobLog.Id"/>.
    /// </para>
    /// </remarks>
    public async Task<List<JobProgressModel>> GetProgress(Guid jobId)
    {
        var newest = ProgressRows(jobId)
            .GroupBy(x => x.Name ?? string.Empty)
            .Select(x =>
                new
                {
                    Name = x.Key,
                    Timestamp = x.Max(y => y.Timestamp),
                });

        var rows = await ProgressRows(jobId)
            .Join(
                newest,
                x =>
                    new
                    {
                        Name = x.Name ?? string.Empty,
                        x.Timestamp,
                    },
                x =>
                    new
                    {
                        x.Name,
                        x.Timestamp,
                    },
                (row, bar) =>
                    new
                    {
                        bar.Name,
                        row.Id,
                        Value = row.Value!.Value,
                        row.Timestamp,
                    })
            .ToListAsync();

        return
        [
            .. rows
                .GroupBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => x.MaxBy(y => y.Id)!)
                .Select(x =>
                    new JobProgressModel
                    {
                        Name = x.Name,
                        Value = x.Value,
                        UpdatedAt = x.Timestamp,
                    })
                .OrderBy(x => x.Name, StringComparer.Ordinal),
        ];
    }

    private IQueryable<JobLog> ProgressRows(Guid jobId) =>
        _context.Set<JobLog>()
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Where(x => x.EventType == JobLogEventTypes.Progress)
            .Where(x => x.Value != null);
}
