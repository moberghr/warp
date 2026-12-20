using Shouldly;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

// IServerTask.ClusterWide replaces LockKey in 11.0. Until then its default follows LockKey, so a task written before
// it existed keeps its shape, and a task that overrides it is read by it alone.
[Trait("Category", "NoDb")]
public class ServerTaskClusterWideTests
{
    [TimedTheory]
    [InlineData("warp:some-task", false)]
    [InlineData(null, true)]
    public void From_TaskWithOnlyALockKey_IsLocalExactlyWhenTheKeyIsNull(string? lockKey, bool expectedLocal)
    {
        var info = ServerTaskInfo.From(new KeyOnlyTask(lockKey));

        info.IsLocal.ShouldBe(expectedLocal);
    }

    [TimedTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void From_TaskOverridingClusterWide_IsReadByItAloneWhateverItsLockKey(bool clusterWide, bool expectedLocal)
    {
        var info = ServerTaskInfo.From(new ClusterWideTask(clusterWide, lockKey: clusterWide ? null : "warp:ignored"));

        info.IsLocal.ShouldBe(expectedLocal);
    }

    private sealed class KeyOnlyTask(string? lockKey) : IServerTask
    {
        public string Name => "key-only";

        public string? LockKey => lockKey;

        public TimeSpan? DefaultInterval => TimeSpan.FromMinutes(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class ClusterWideTask(bool clusterWide, string? lockKey) : IServerTask
    {
        public string Name => "cluster-wide";

        public string? LockKey => lockKey;

        public bool ClusterWide => clusterWide;

        public TimeSpan? DefaultInterval => TimeSpan.FromMinutes(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
