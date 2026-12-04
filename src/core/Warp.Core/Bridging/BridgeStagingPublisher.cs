using Microsoft.EntityFrameworkCore;
using Warp.Core.Handlers;
using Warp.Core.Helper;

namespace Warp.Core.Bridging;

// The IPublisher a mapper's Enqueue delegate is handed by the listener: it stages rows on the server context (§2.14)
// exactly as Publisher does on TContext (publish pipeline, trace, "Created" log), so the listener never resolves the
// host's DbContext. Saving is the listener's: the job, the inbox row and the counters commit in one save.
internal sealed class BridgeStagingPublisher : IPublisher
{
    private readonly JobStaging _staging;

    public BridgeStagingPublisher(DbContext serverContext, WarpConfiguration configuration, TimeProvider time, IServiceProvider scopedServices)
    {
        _staging = new JobStaging(serverContext, configuration, time, scopedServices, static () => { });
    }

    public Task<Guid> Publish<T>(T message)
        where T : class, IMessage => _staging.CreateMessage(message);

    public Task<Guid> Publish<T>(T message, string? queue)
        where T : class, IMessage => _staging.CreateMessage(message, queue);

    public Task<Guid> Enqueue<T>(T job)
        where T : class, IJob => _staging.CreateJob(job, null, null, null);

    public Task<Guid> Enqueue<T>(T job, string? queue)
        where T : class, IJob => _staging.CreateJob(job, null, queue, null);

    public Task<Guid> Enqueue<T>(T job, Guid parentJobId)
        where T : class, IJob => _staging.CreateJob(job, null, null, parentJobId);

    public Task<Guid> Enqueue<T>(T job, Guid parentJobId, string? queue)
        where T : class, IJob => _staging.CreateJob(job, null, queue, parentJobId);

    public Task<Guid> Enqueue<T>(T job, JobParameters jobParameters)
        where T : class, IJob => _staging.CreateJob(job, jobParameters.ScheduleTime, jobParameters.Queue, jobParameters.ParentId, jobParameters.Metadata);

    public Task<Guid> Schedule<T>(T job, DateTime scheduleTime)
        where T : class, IJob => _staging.CreateJob(job, scheduleTime, null, null);

    public Task<Guid> Schedule<T>(T job, DateTime scheduleTime, string? queue)
        where T : class, IJob => _staging.CreateJob(job, scheduleTime, queue, null);

    public Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId)
        where T : class, IJob => _staging.CreateJob(job, scheduleTime, null, parentJobId);

    public Task<Guid> Schedule<T>(T job, DateTime scheduleTime, Guid parentJobId, string? queue)
        where T : class, IJob => _staging.CreateJob(job, scheduleTime, queue, parentJobId);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("A bridge mapper stages its job only; the listener saves it with the inbox row.");
}
