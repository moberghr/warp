using Shouldly;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

// IServerTask.ClusterWide decides where a task runs: cluster-wide (one server at a time, under its lease) unless the
// task overrides it to false (every server runs it for itself, as the heartbeat does).
[Trait("Category", "NoDb")]
public class ServerTaskClusterWideTests
{
    [TimedFact]
    public void From_TaskThatDoesNotOverrideClusterWide_IsClusterWide()
    {
        var info = ServerTaskInfo.From(new DefaultTask());

        info.IsLocal.ShouldBeFalse();
    }

    [TimedTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void From_TaskOverridingClusterWide_IsReadByIt(bool clusterWide, bool expectedLocal)
    {
        var info = ServerTaskInfo.From(new ClusterWideTask(clusterWide));

        info.IsLocal.ShouldBe(expectedLocal);
    }

    private sealed class DefaultTask : IServerTask
    {
        public string Name => "default";

        public TimeSpan? DefaultInterval => TimeSpan.FromMinutes(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class ClusterWideTask(bool clusterWide) : IServerTask
    {
        public string Name => "cluster-wide";

        public bool ClusterWide => clusterWide;

        public TimeSpan? DefaultInterval => TimeSpan.FromMinutes(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
