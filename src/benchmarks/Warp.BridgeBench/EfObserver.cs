using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.BridgeBench;

/// <summary>
/// Counts what EF sends to the database in this process, from EF's own diagnostic events (no interceptor, so the
/// server context is observed without touching its options): commands and commits overall, and for the listener's
/// receive commit (the save that inserts a <c>ReceivedMessage</c> row) its duration and command count. The harness's own
/// queries carry <see cref="HarnessTag"/> and are left out.
/// </summary>
public sealed class EfObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    public const string HarnessTag = "bridge-bench-harness";

    private static readonly string CommandExecuted = RelationalEventId.CommandExecuted.Name!;
    private static readonly string TransactionCommitted = RelationalEventId.TransactionCommitted.Name!;
    private static readonly string SaveStarting = CoreEventId.SaveChangesStarting.Name!;
    private static readonly string SaveCompleted = CoreEventId.SaveChangesCompleted.Name!;
    private static readonly Regex ShapePattern = new(@"\b(?<verb>INSERT INTO|UPDATE|DELETE FROM|MERGE INTO|MERGE|SELECT\b.*?\bFROM)\s+(?<table>[\w.""\[\]]+)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.Singleline | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private readonly ConcurrentDictionary<DbContext, SaveState> _saves = new();
    private readonly List<IDisposable> _subscriptions = [];
    private long _commands;
    private long _commits;
    private long _listenerSaves;
    private long _listenerSaveTicks;
    private long _listenerSaveCommands;
    private readonly ConcurrentDictionary<string, long> _commandShapes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _commitShapes = new(StringComparer.Ordinal);

    /// <summary>Also tally commands by shape (verb + table) and commits by what they committed. Off by default.</summary>
    public bool Capture { get; set; }

    public IReadOnlyDictionary<string, long> CommandShapes => _commandShapes;

    public IReadOnlyDictionary<string, long> CommitShapes => _commitShapes;

    public void Start() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

    public void Reset()
    {
        Interlocked.Exchange(ref _commands, 0);
        Interlocked.Exchange(ref _commits, 0);
        Interlocked.Exchange(ref _listenerSaves, 0);
        Interlocked.Exchange(ref _listenerSaveTicks, 0);
        Interlocked.Exchange(ref _listenerSaveCommands, 0);
        _commandShapes.Clear();
        _commitShapes.Clear();
    }

    public EfSnapshot Snapshot() => new(
        Interlocked.Read(ref _commands),
        Interlocked.Read(ref _commits),
        Interlocked.Read(ref _listenerSaves),
        Interlocked.Read(ref _listenerSaveTicks) * 1000.0 / Stopwatch.Frequency,
        Interlocked.Read(ref _listenerSaveCommands));

    public void OnNext(DiagnosticListener value)
    {
        if (string.Equals(value.Name, DbLoggerCategory.Name, StringComparison.Ordinal))
        {
            _subscriptions.Add(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (string.Equals(value.Key, CommandExecuted, StringComparison.Ordinal) && value.Value is CommandExecutedEventData command)
        {
            if (command.Command.CommandText.Contains(HarnessTag, StringComparison.Ordinal))
            {
                return;
            }

            Interlocked.Increment(ref _commands);
            var inSave = command.Context is { } saving && _saves.ContainsKey(saving);
            if (Capture)
            {
                var shape = Shape(command.Command.CommandText);
                _commandShapes.AddOrUpdate((inSave ? "save: " : "query: ") + shape, 1, (_, x) => x + 1);
                if (inSave)
                {
                    _saves[command.Context!].Tables.Add(shape);
                }
            }

            if (command.Context is { } context && _saves.TryGetValue(context, out var save))
            {
                save.Commands++;
                if (command.Command.CommandText.Contains("received_message", StringComparison.OrdinalIgnoreCase)
                    || command.Command.CommandText.Contains("ReceivedMessage", StringComparison.Ordinal))
                {
                    save.Listener = true;
                }
            }

            return;
        }

        if (string.Equals(value.Key, TransactionCommitted, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _commits);
            if (Capture && value.Value is TransactionEndEventData committed)
            {
                var key = committed.Context is { } owner && _saves.TryGetValue(owner, out var open)
                    ? "save: " + string.Join(" + ", open.Tables.Order(StringComparer.Ordinal))
                    : "transaction outside a save: " + (committed.Context?.GetType().Name ?? "no context");
                _commitShapes.AddOrUpdate(key, 1, (_, x) => x + 1);
            }

            return;
        }

        if (string.Equals(value.Key, SaveStarting, StringComparison.Ordinal) && value.Value is DbContextEventData starting && starting.Context is { } started)
        {
            _saves[started] = new SaveState { StartedAt = Stopwatch.GetTimestamp() };

            return;
        }

        if (string.Equals(value.Key, SaveCompleted, StringComparison.Ordinal) && value.Value is DbContextEventData completed && completed.Context is { } done
            && _saves.TryRemove(done, out var finished) && finished.Listener)
        {
            Interlocked.Increment(ref _listenerSaves);
            Interlocked.Add(ref _listenerSaveTicks, Stopwatch.GetTimestamp() - finished.StartedAt);
            Interlocked.Add(ref _listenerSaveCommands, finished.Commands);
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    private sealed class SaveState
    {
        public long StartedAt { get; init; }

        public int Commands { get; set; }

        public bool Listener { get; set; }

        public HashSet<string> Tables { get; } = new(StringComparer.Ordinal);
    }

    // "INSERT warp.SentMessage": the first statement's verb and table, the parameters and the rest left out.
    private static string Shape(string sql)
    {
        var match = ShapePattern.Match(sql);
        if (match.Success)
        {
            var verb = match.Groups["verb"].Value.ToUpperInvariant().Split(' ')[0];
            var table = match.Groups["table"].Value.Replace("\"", string.Empty, StringComparison.Ordinal).Trim('[', ']');

            return $"{verb} {table}";
        }

        var firstLine = sql.Split('\n')[0].Trim();

        return firstLine[..Math.Min(60, firstLine.Length)];
    }
}

public sealed record EfSnapshot(long Commands, long Commits, long ListenerSaves, double ListenerSaveMs, long ListenerSaveCommands);
