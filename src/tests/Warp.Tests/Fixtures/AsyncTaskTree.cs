using System.Collections;
using System.Reflection;
using System.Text;
using System.Threading.Tasks.Sources;

namespace Warp.Tests.Fixtures;

// Test-only diagnostics (StallWatchdog): what an unfinished task is waiting FOR. An async method's task is the
// runtime's AsyncStateMachineBox, whose StateMachine field holds the compiler's state machine: its <>1__state says
// which await it is suspended at, and its awaiter fields (<>u__N) and hoisted locals hold the tasks it waits on. Each
// unfinished one is followed in turn, down to a task that is not an async method (a TaskCompletionSource, a delay, a
// WhenAll, a semaphore wait), which is where the chain ends. No thread is needed for that, so it shows a hang that no
// thread's stack does.
internal static class AsyncTaskTree
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MaxDepth = 25;

    // The unfinished tasks reachable from an object's fields (a hosted service: its scheduler, entries, loops), each
    // described as below. For a task that does not reference what it waits on (Task.Run's unwrap promise).
    public static string DescribeOwner(object owner)
    {
        var report = new StringBuilder();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var tasks = new List<(string Path, Task Task)>();
        Collect(owner, owner.GetType().Name, 0, tasks, new HashSet<object>(ReferenceEqualityComparer.Instance));
        foreach (var (path, task) in tasks)
        {
            report.AppendLine($"  {path}:");
            Walk(task, 2, report, seen);
        }

        return report.ToString();
    }

    // Every pending async method of Warp's own assemblies in the runtime's active-task list (s_currentActiveTasks, kept
    // while Task.s_asyncDebuggingEnabled is on), with the await each is suspended at and what that await waits on.
    public static string DescribeActiveWarpMethods()
    {
        var active = typeof(Task).GetField("s_currentActiveTasks", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as IDictionary;
        if (active is null)
        {
            return "  (no active-task list)";
        }

        List<Task> tasks;
        lock (active)
        {
            tasks = [.. active.Values.OfType<Task>()];
        }

        var report = new StringBuilder();
        foreach (var task in tasks.Where(x => !x.IsCompleted))
        {
            var stateMachine = task.GetType().GetField("StateMachine", Fields)?.GetValue(task);
            var name = stateMachine?.GetType().FullName ?? string.Empty;
            if (!name.StartsWith("Warp.", StringComparison.Ordinal) || name.StartsWith("Warp.Tests.", StringComparison.Ordinal))
            {
                continue;
            }

            var state = stateMachine!.GetType().GetField("<>1__state", Fields)?.GetValue(stateMachine);
            var awaits = stateMachine.GetType().GetFields(Fields)
                .Where(x => x.Name.StartsWith("<>u__", StringComparison.Ordinal))
                .SelectMany(x => TasksIn(x.GetValue(stateMachine)).Select(y => $"{x.Name}={Name(y.GetType())}{(y is Task t ? " " + t.Status : string.Empty)}"));
            report.AppendLine($"  {name} state={state} awaiting: {string.Join("; ", awaits)}");
        }

        return report.ToString();
    }

    public static string Describe(Task task)
    {
        var report = new StringBuilder();
        Walk(task, 0, report, new HashSet<object>(ReferenceEqualityComparer.Instance));

        return report.ToString();
    }

    private static void Walk(object? node, int depth, StringBuilder report, HashSet<object> seen)
    {
        if (node is null || depth > MaxDepth || !seen.Add(node))
        {
            return;
        }

        var indent = new string(' ', depth * 2);
        if (node is Task { IsCompleted: true })
        {
            return;
        }

        var stateMachine = node.GetType().GetField("StateMachine", Fields)?.GetValue(node);
        if (stateMachine is null)
        {
            report.AppendLine($"{indent}- {Name(node.GetType())} {(node is Task t ? t.Status.ToString() : string.Empty)}");
            foreach (var child in Children(node))
            {
                Walk(child, depth + 1, report, seen);
            }

            return;
        }

        var state = stateMachine.GetType().GetField("<>1__state", Fields)?.GetValue(stateMachine);
        report.AppendLine($"{indent}- {Name(stateMachine.GetType())} state={state}");
        foreach (var field in stateMachine.GetType().GetFields(Fields))
        {
            if (field.Name.StartsWith("<>t__builder", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var child in TasksIn(field.GetValue(stateMachine)))
            {
                if (child is Task { IsCompleted: false } || child is not Task)
                {
                    report.AppendLine($"{indent}  via {field.Name}:");
                    Walk(child, depth + 1, report, seen);
                }
            }
        }
    }

    private static void Collect(object? node, string path, int depth, List<(string Path, Task Task)> tasks, HashSet<object> seen)
    {
        if (node is null || depth > 5 || node is string || node.GetType().IsPrimitive || !seen.Add(node))
        {
            return;
        }

        if (node is Task task)
        {
            if (!task.IsCompleted)
            {
                tasks.Add((path, task));
            }

            return;
        }

        var type = node.GetType();
        if (type.Namespace is { } ns && !ns.StartsWith("Warp", StringComparison.Ordinal) && node is not IEnumerable)
        {
            return;
        }

        if (node is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                Collect(entry.Value, $"{path}[{entry.Key}]", depth + 1, tasks, seen);
            }

            return;
        }

        if (node is IEnumerable items and not IQueryable)
        {
            var i = 0;
            foreach (var item in items)
            {
                Collect(item, $"{path}[{i++}]", depth + 1, tasks, seen);
            }

            return;
        }

        foreach (var field in type.GetFields(Fields))
        {
            if (!field.FieldType.IsPrimitive && field.FieldType != typeof(string))
            {
                Collect(field.GetValue(node), $"{path}.{field.Name}", depth + 1, tasks, seen);
            }
        }
    }

    // The tasks a non-async task waits on: a WhenAll's or a continuation's inner tasks, a TCS's nothing.
    private static IEnumerable<object> Children(object node)
    {
        foreach (var field in node.GetType().GetFields(Fields))
        {
            if (field.Name is "m_stateObject" or "m_continuationObject" or "m_parent" or "m_contingentProperties")
            {
                continue;
            }

            foreach (var child in TasksIn(field.GetValue(node)))
            {
                yield return child;
            }
        }
    }

    // Tasks held directly, in an array or list, or inside an awaiter (TaskAwaiter.m_task, ValueTaskAwaiter._value,
    // ConfiguredTaskAwaitable's m_task).
    private static IEnumerable<object> TasksIn(object? value)
    {
        switch (value)
        {
            case null:
                yield break;
            case Task task:
                yield return task;
                yield break;
            case string:
                yield break;
            case IEnumerable items when value.GetType().IsArray || value is IList:
                foreach (var item in items)
                {
                    if (item is Task task)
                    {
                        yield return task;
                    }
                }

                yield break;
        }

        var type = value.GetType();
        if (!type.IsValueType || type.IsPrimitive || type.IsEnum)
        {
            yield break;
        }

        foreach (var field in type.GetFields(Fields))
        {
            var inner = field.GetValue(value);
            if (inner is Task task)
            {
                yield return task;
            }
            else if (inner is not null && inner.GetType().IsValueType && !inner.GetType().IsPrimitive && inner.GetType().Name.Contains("Awaiter", StringComparison.Ordinal))
            {
                foreach (var nested in TasksIn(inner))
                {
                    yield return nested;
                }
            }
            else if (inner is IValueTaskSource source)
            {
                yield return source;
            }
        }
    }

    private static string Name(Type type)
    {
        var name = type.FullName ?? type.Name;

        return name.Length <= 160 ? name : name[..160];
    }
}
