using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Warp.Worker.Services;

namespace Warp.Tests.Worker;

// IServerTask.ClusterWide decides where a task runs: cluster-wide (one server at a time, under its lease), or every
// server for itself (the heartbeat). It has no default: every task states it.
[Trait("Category", "NoDb")]
public class ServerTaskClusterWideTests
{
    private static readonly string[] PerServerTasks = ["Heartbeat", "IdleCollectionTask"];

    [TimedTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void From_ATask_ReadsItsClusterWide(bool clusterWide, bool expectedLocal)
    {
        var info = ServerTaskInfo.From(new ClusterWideTask(clusterWide));

        info.IsLocal.ShouldBe(expectedLocal);
    }

    [TimedFact]
    public void ClusterWide_WarpsOwnTasks_OnlyTheHeartbeatAndIdleCollectionRunOnEveryServer()
    {
        var tasks = typeof(IServerTask).Assembly
            .GetTypes()
            .Where(x => typeof(IServerTask).IsAssignableFrom(x))
            .Where(x => x is { IsClass: true, IsAbstract: false })
            .Select(x =>
                new
                {
                    Name = x.IsGenericTypeDefinition ? x.Name[..x.Name.IndexOf('`', StringComparison.Ordinal)] : x.Name,
                    Task = (IServerTask)RuntimeHelpers.GetUninitializedObject(
                        x.IsGenericTypeDefinition ? x.MakeGenericType(typeof(DbContext)) : x),
                })
            .ToList();

        tasks.Count.ShouldBe(16);
        tasks.Where(x => !x.Task.ClusterWide)
            .Select(x => x.Name)
            .Order(StringComparer.Ordinal)
            .ShouldBe(PerServerTasks);
    }

    private sealed class ClusterWideTask(bool clusterWide) : IServerTask
    {
        public string Name => "cluster-wide";

        public bool ClusterWide => clusterWide;

        public TimeSpan? DefaultInterval => TimeSpan.FromMinutes(1);

        public Task<string?> ExecuteAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
