using System.Collections;
using System.Reflection;

namespace Warp.Tests.Fixtures;

// Says where a pending async method is waiting, by walking the compiler's state machines down from its task: a
// suspended method keeps the task it awaits in an awaiter field, and a Debug build hoists every local, so the tasks a
// method awaits together (a list passed to Task.WhenAll) are reachable too. Each line is one method and the await it is
// suspended at (the state machine's state); the last lines are what nothing above can explain, such as a semaphore wait
// or a channel read. Runtime internals read by reflection, so best effort and for diagnostics only.
internal static class AsyncChain
{
    private const int MaxDepth = 40;
    private const int MaxLines = 120;
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly FieldInfo? TrackingField = typeof(Task).GetField("s_asyncDebuggingEnabled", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly FieldInfo? ActiveTasksField = typeof(Task).GetField("s_currentActiveTasks", BindingFlags.Static | BindingFlags.NonPublic);

    // Has the runtime keep every pending async method in a registry, as a debugger does, so a chain can be read past a
    // Task.Run (whose promise does not hold the task it waits for). Costs a lock per async method, so SQLite runs only.
    public static void Track() => TrackingField?.SetValue(null, true);

    public static IReadOnlyList<string> Describe(Task task)
    {
        var lines = new List<string>();
        Walk(task, 0, lines, new HashSet<object>(ReferenceEqualityComparer.Instance));

        return lines;
    }

    // Every pending async method of the given objects (an instance method's state machine keeps its "this"), each
    // with the chain below it, a chain already printed under another one not repeated.
    public static IReadOnlyList<string> DescribeMethodsOf(IReadOnlyCollection<object> owners)
    {
        var owned = new HashSet<object>(owners, ReferenceEqualityComparer.Instance);
        var roots = new List<Task>();
        if (ActiveTasksField?.GetValue(null) is not IDictionary active)
        {
            return ["(no active-task registry: AsyncChain.Track was not called, or the runtime renamed it)"];
        }

        lock (active)
        {
            foreach (DictionaryEntry entry in active)
            {
                if (entry.Value is Task { IsCompleted: false } task && OwnerOf(task) is { } owner && owned.Contains(owner))
                {
                    roots.Add(task);
                }
            }
        }

        // Outermost first, so a method is printed under the one awaiting it rather than on its own.
        var awaited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var root in roots)
        {
            var below = new HashSet<object>(ReferenceEqualityComparer.Instance);
            Walk(root, 0, [], below);
            below.Remove(root);
            awaited.UnionWith(below);
        }

        var lines = new List<string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var root in roots.OrderBy(awaited.Contains))
        {
            Walk(root, 0, lines, seen);
        }

        return lines;
    }

    private static object? OwnerOf(Task task)
    {
        var machine = task.GetType().GetField("StateMachine", Fields)?.GetValue(task);

        return machine?.GetType().GetField("<>4__this", Fields)?.GetValue(machine);
    }

    private static void Walk(object awaited, int depth, List<string> lines, HashSet<object> seen)
    {
        if (awaited is Task { IsCompleted: true } || depth > MaxDepth || lines.Count >= MaxLines || !seen.Add(awaited))
        {
            return;
        }

        var indent = new string(' ', 2 * depth);
        var machine = awaited is Task ? awaited.GetType().GetField("StateMachine", Fields)?.GetValue(awaited) : null;
        if (machine == null)
        {
            lines.Add($"{indent}{TypeName(awaited.GetType())}");

            return;
        }

        var type = machine.GetType();
        lines.Add($"{indent}{TypeName(type.DeclaringType)}.{MethodName(type)} at await {type.GetField("<>1__state", Fields)?.GetValue(machine)}");
        foreach (var field in type.GetFields(Fields))
        {
            foreach (var inner in AwaitedIn(field.GetValue(machine), 0))
            {
                Walk(inner, depth + 1, lines, seen);
            }
        }
    }

    // The tasks (and value-task sources) a state machine field holds: a task, the task inside an awaiter or a ValueTask,
    // or the tasks of a materialized collection. Never a lazy sequence: enumerating one would run its selector again.
    private static IEnumerable<object> AwaitedIn(object? value, int depth)
    {
        if (value is null or string || depth > 2)
        {
            yield break;
        }

        if (value is Task task)
        {
            yield return task;

            yield break;
        }

        if (value is ICollection items)
        {
            foreach (var item in items)
            {
                if (item is Task itemTask)
                {
                    yield return itemTask;
                }
            }

            yield break;
        }

        var type = value.GetType();
        if (!type.IsValueType)
        {
            // A ValueTask's source that is not a task (a channel's read, a pooled async operation) ends the chain.
            if (depth > 0 && type.GetInterfaces().Any(x => x.Name.StartsWith("IValueTaskSource", StringComparison.Ordinal)))
            {
                yield return value;
            }

            yield break;
        }

        foreach (var field in type.GetFields(Fields))
        {
            foreach (var inner in AwaitedIn(field.GetValue(value), depth + 1))
            {
                yield return inner;
            }
        }
    }

    private static string TypeName(Type? type)
    {
        if (type == null)
        {
            return "?";
        }

        var name = type.Name.Split('`')[0];

        return type.DeclaringType is { } outer ? $"{TypeName(outer)}+{name}" : name;
    }

    private static string MethodName(Type stateMachine)
    {
        var name = stateMachine.Name;
        var end = name.IndexOf('>', StringComparison.Ordinal);

        return name.StartsWith('<') && end > 1 ? name[1..end] : name;
    }
}
