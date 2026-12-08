using System.Text.Json;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

/// <summary>
/// For a queue that carries one kind of message: every message's body is a <typeparamref name="T"/>, whatever its
/// attributes say. Built by <see cref="BridgeMappers.OneType{T}"/> or <see cref="BridgeListenerOptions.Receive{T}"/>.
/// </summary>
/// <typeparam name="T">The job type every message becomes.</typeparam>
public sealed class BridgeSingleTypeMapper<T> : IBridgeMessageMapper
    where T : class, IJob
{
    private readonly JsonSerializerOptions _jsonOptions;

    internal BridgeSingleTypeMapper(JsonSerializerOptions? jsonOptions)
    {
        _jsonOptions = jsonOptions ?? BridgeJsonBody.DefaultOptions;
    }

    /// <inheritdoc />
    public IReadOnlyList<Type> JobTypes { get; } = [typeof(T)];

    /// <inheritdoc />
    public BridgeMapResult Map(BridgeInboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // The dashboard's name for what was received; nothing is read from the message to pick the type.
        return BridgeJsonBody.Map<T>(message, BridgeTypeNames.DefaultFor(typeof(T)) ?? typeof(T).Name, _jsonOptions);
    }
}
