using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Handlers;

namespace Warp.Bridge.Sqs;

/// <summary>Configures the job types sent to SQS. Passed to <c>UseSqsBridge</c>.</summary>
public sealed class SqsBridgeBuilder
{
    private readonly List<Action<IWarpBuilder>> _registrations = [];

    internal SqsBridgeBuilder()
    {
    }

    /// <summary>
    /// Sends every enqueued <typeparamref name="T"/> to SQS through Warp's bridge send: the job row is the outbox
    /// row and a failed send is an ordinary job failure. A type sent this way cannot also have a local handler.
    /// </summary>
    [RegistersJobHandler]
    public SqsSendTargetBuilder<T> Send<T>()
        where T : class, IJob
    {
        var target = new SqsSendTargetBuilder<T>();
        _registrations.Add(builder =>
        {
            var queueUrl = target.QueueUrl
                ?? throw new InvalidOperationException($"Send<{typeof(T).Name}>() needs a target: call ToQueue(url).");
            builder.AddBridgeSend<T>(SqsBridgeBroker.Kind, queueUrl, x =>
            {
                if (target.TypeAttributeName is { } name)
                {
                    x.TypeAttributeName = name;
                }

                if (target.TypeAttributeValue is { } value)
                {
                    x.TypeAttributeValue = value;
                }
            });
        });

        return target;
    }

    /// <summary>
    /// Sends every job type assignable to <typeparamref name="TMarker"/> (an interface or base class of your own) to
    /// one queue, each with its default type attribute (its simple name). An explicit <see cref="Send{T}"/> of a
    /// matched type wins, so "all of them to one queue, except these" works in either order. A matched type cannot
    /// also have a local handler; the host fails at startup if it does.
    /// </summary>
    [RegistersJobHandler(ByMarker = true)]
    public SqsSendAllTargetBuilder<TMarker> SendAll<TMarker>()
        where TMarker : class
    {
        var target = new SqsSendAllTargetBuilder<TMarker>();
        _registrations.Add(builder =>
        {
            var queueUrl = target.QueueUrl
                ?? throw new InvalidOperationException($"SendAll<{typeof(TMarker).Name}>() needs a target: call ToQueue(url).");
            builder.AddBridgeSendAll<TMarker>(SqsBridgeBroker.Kind, queueUrl, target.TypeAttributeName);
        });

        return target;
    }

    internal void Apply(IWarpBuilder builder)
    {
        foreach (var registration in _registrations)
        {
            registration(builder);
        }
    }
}
