using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

// Reads its own job row while it runs, as its claim left it, and keeps it for the test.
public class RowSnapshotRequest : IJob
{
    public bool Fail { get; set; }
}

public class RowSnapshotCommand(RowSnapshots snapshots, TestContext context, IJobContext job) : IJobHandler<RowSnapshotRequest>
{
    public async Task HandleAsync(RowSnapshotRequest message, CancellationToken cancellationToken)
    {
        snapshots.Claimed[job.JobId] = await context.Set<Job>()
            .AsNoTracking()
            .Where(x => x.Id == job.JobId)
            .SingleAsync(cancellationToken);

        if (message.Fail)
        {
            throw new InvalidOperationException("Failed on purpose");
        }
    }
}

public sealed class RowSnapshots
{
    public ConcurrentDictionary<Guid, Job> Claimed { get; } = new();
}
