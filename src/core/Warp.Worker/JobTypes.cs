using System.Collections.Concurrent;
using Warp.Core.Handlers;

namespace Warp.Worker;

/// <summary>
/// Resolves a job's stored assembly-qualified type name to its <see cref="Type"/>, once per name per
/// process. <see cref="Type.GetType(string)"/> parses the name and goes through the assembly loader on
/// every call; executing a job resolves its message type (and a routed child its handler type), so it ran
/// for every job, about a tenth of the worker's CPU on a drain profile.
/// <para>
/// A name resolves only to a type Warp can run: <see cref="Resolve"/> to an <see cref="IJob"/> or
/// <see cref="IMessage"/>, <see cref="ResolveHandler"/> to a class implementing <see cref="IJobHandler{T}"/> or
/// <see cref="IMessageHandler{T}"/>. Any other type is answered as a name that does not resolve, so the caller
/// fails the job as it does for an unknown type, before its payload is deserialized. The check runs once, with
/// the resolution, and only accepted types are cached: a name that does not resolve or is refused is not (the
/// caller fails the job, and the assembly may still be loaded later).
/// </para>
/// </summary>
internal static class JobTypes
{
    private static readonly ConcurrentDictionary<string, Type> Requests = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Type> Handlers = new(StringComparer.Ordinal);

    public static Type? Resolve(string assemblyQualifiedName) =>
        Requests.TryGetValue(assemblyQualifiedName, out var cached)
            ? cached
            : Load(assemblyQualifiedName, Requests, IsRequest);

    public static Type? ResolveHandler(string assemblyQualifiedName) =>
        Handlers.TryGetValue(assemblyQualifiedName, out var cached)
            ? cached
            : Load(assemblyQualifiedName, Handlers, IsHandler);

    private static Type? Load(string assemblyQualifiedName, ConcurrentDictionary<string, Type> cache, Func<Type, bool> accepts)
    {
        var type = Type.GetType(assemblyQualifiedName);
        if (type == null || !accepts(type))
        {
            return null;
        }

        cache.TryAdd(assemblyQualifiedName, type);

        return type;
    }

    private static bool IsRequest(Type type) =>
        !type.ContainsGenericParameters
        && (typeof(IJob).IsAssignableFrom(type) || typeof(IMessage).IsAssignableFrom(type));

    private static bool IsHandler(Type type) =>
        type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
        && Array.Exists(type.GetInterfaces(), IsHandlerInterface);

    private static bool IsHandlerInterface(Type type)
    {
        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();

        return definition == typeof(IJobHandler<>) || definition == typeof(IMessageHandler<>);
    }
}
