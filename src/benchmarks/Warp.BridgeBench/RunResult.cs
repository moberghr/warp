namespace Warp.BridgeBench;

/// <summary>
/// One run's numbers. "Staged" is the receive side alone: messages received, mapped and committed with their inbox
/// rows. "Executed" is jobs completed. Rates are messages per second over the wall clock from the server's start
/// (<c>*Rate</c>) and between the first and last row's own timestamp (<c>*Steady</c>, without start-up).
/// The <c>Staged*</c> counts are read when staging finished; the others at the end of the window.
/// </summary>
public sealed record RunResult(
    string Mode,
    string Db,
    string BrokerKind,
    int N,
    int Listeners,
    int MaxMessages,
    bool Execute,
    int Workers,
    string Target,
    int Run,
    DateTime WindowStart,
    double? StagedSeconds,
    double? StagedRate,
    double? StagedSteady,
    double? ExecutedSeconds,
    double? ExecutedRate,
    double? ExecutedSteady,
    double StagedCommandsPerMessage,
    double StagedCommitsPerMessage,
    double CommandsPerMessage,
    double CommitsPerMessage,
    long ListenerSaves,
    double? ListenerSaveMs,
    double? ListenerSaveCommands,
    BrokerSnapshot BrokerAtStaged,
    BrokerSnapshot BrokerTimes,
    double StagedCpuMsPerMessage,
    double CpuMsPerMessage,
    int Cpus,
    double LoadAverage,
    Dictionary<string, long>? CommandShapes = null,
    Dictionary<string, long>? CommitShapes = null)
{
    public string Key => Mode switch
    {
        "receive" => $"receive {BrokerKind} L={Listeners} max={MaxMessages}{(Execute ? $" +exec w={Workers}" : string.Empty)}",
        "enqueue" => $"enqueue loops={Listeners} batch={MaxMessages}",
        "send" => $"send {BrokerKind} {Target} w={Workers}",
        _ => $"drain noop w={Workers}",
    };
}
