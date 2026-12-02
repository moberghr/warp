using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Handlers;

namespace Warp.Bridge.Sqs;

/// <summary>Configures the job types the bridge sends to SQS. Passed to <c>UseSqsBridge</c>.</summary>
public sealed class SqsBridgeBuilder
{
    private readonly List<Action> _validations = [];

    internal SqsBridgeBuilder(IServiceCollection services)
    {
        Services = services;
    }

    internal IServiceCollection Services { get; }

    internal List<SqsSendRegistration> Registrations { get; } = [];

    /// <summary>
    /// Sends every enqueued <typeparamref name="T"/> to SQS: the bridge registers itself as the
    /// type's <see cref="IJobHandler{T}"/>, so the job row is the outbox row and a failed send is an
    /// ordinary Warp job failure. A type sent this way cannot also have a local handler; the host
    /// fails at startup if it does.
    /// </summary>
    public SqsSendTargetBuilder<T> Send<T>()
        where T : class, IJob
    {
        if (Services.Any(x => x.ServiceType == typeof(SqsSendTarget<T>)))
        {
            throw new InvalidOperationException($"{typeof(T).Name} is already sent by the SQS bridge; call Send<{typeof(T).Name}>() once.");
        }

        var target = new SqsSendTarget<T>();
        Services.AddSingleton(target);
        Services.AddTransient<IJobHandler<T>, SqsSendHandler<T>>();
        Registrations.Add(new SqsSendRegistration(typeof(T), typeof(IJobHandler<T>), typeof(SqsSendHandler<T>)));
        _validations.Add(() =>
        {
            if (target.QueueUrl is null)
            {
                throw new InvalidOperationException($"Send<{typeof(T).Name}>() needs a target: call ToQueue(url).");
            }
        });

        return new SqsSendTargetBuilder<T>(target);
    }

    internal void Validate()
    {
        foreach (var validation in _validations)
        {
            validation();
        }
    }
}
