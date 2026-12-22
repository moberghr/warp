using System.Collections.Concurrent;
using Warp.Core.Handlers;

namespace Warp.Worker;

// The handler type of each job type, for an attempt whose row names none (a plain job's first attempt, and every
// requeue that clears it). The worker needs the concrete type before the pipeline (the policy behaviours read its
// attributes, and the row stores it), and learning it means resolving an instance: without this, every such attempt
// built its transient handler twice, once to learn the type and once to run it. One per host: hosts in one process
// may register different handlers for one job type. The last registration of a closed service is fixed once the
// provider is built, so the first instance's type is the one every later resolve returns (a factory registration
// that returns different types from call to call is not supported).
internal sealed class JobHandlerTypes
{
    private readonly ConcurrentDictionary<Type, Type> _byJobType = new();

    public Type? Resolve(Type jobType, IServiceProvider provider)
    {
        if (_byJobType.TryGetValue(jobType, out var known))
        {
            return known;
        }

        var discovered = JobDispatcher.DiscoverJobHandler(jobType, provider);
        if (discovered != null)
        {
            _byJobType.TryAdd(jobType, discovered);
        }

        return discovered;
    }
}
