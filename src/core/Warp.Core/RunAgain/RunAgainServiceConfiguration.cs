using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Warp.Core.Handlers;

namespace Warp.Core.RunAgain;

public static class RunAgainServiceConfiguration
{
    /// <summary>The limit used when neither the job row nor a <see cref="RunAgainLimitAttribute"/> names one.</summary>
    public const int DefaultMaxRuns = 20;

    /// <summary>
    /// Lets handlers ask to run again later (<see cref="RunAgainExtensions.RunAgainIn"/>).
    /// <paramref name="defaultMaxRuns"/> is the most times a job may be run again when it declares no
    /// <see cref="RunAgainLimitAttribute"/>. Calling it again replaces the default.
    /// </summary>
    public static IWarpBuilder<TContext> AddRunAgain<TContext>(this IWarpBuilder<TContext> builder, int defaultMaxRuns = DefaultMaxRuns)
        where TContext : DbContext
    {
        ArgumentOutOfRangeException.ThrowIfNegative(defaultMaxRuns);

        builder.Services.Replace(ServiceDescriptor.Singleton(new RunAgainSettings(defaultMaxRuns)));

        // Constraint-split shims, as for retry: only job and message pipelines compose the behaviour.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(RunAgainJobPipelineBehavior<,>)));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(RunAgainMessagePipelineBehavior<,>)));

        return builder;
    }
}
