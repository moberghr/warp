namespace Warp.Core.Models;

public sealed class DashboardStatistics
{
    public int Total { get; set; }

    /// <summary>
    /// The same number as <see cref="Created"/>: jobs enqueued and due. Through 10.1 it counted every job whose
    /// schedule time had passed, in any state, which nothing displayed and which read the whole table.
    /// </summary>
    public int Pending { get; set; }

    public int Scheduled { get; set; }

    public int Created { get; set; }

    public int Failed { get; set; }

    public int Completed { get; set; }

    public int Processing { get; set; }

    public int Servers { get; set; }

    /// <summary>
    /// How many jobs a worker is executing now, its pipeline included (a job held by a behaviour before its handler
    /// is called counts, even when it is then put back without the handler running), summed over the servers' last
    /// heartbeats (#560); null while no server reports it. <see cref="Processing"/> counts the job table's rows, which also holds, for a moment, finished jobs
    /// waiting for their worker group's completion batch and prefetched jobs no worker has started, so it can be higher
    /// than the number of workers; this cannot. A change is stored at the server's next heartbeat
    /// (<c>HealthCheckInterval</c>, 5 s by default), so a reader of this value sees it up to that long late, plus
    /// however often it reads.
    /// </summary>
    public int? RunningJobs { get; set; }

    public int Awaiting { get; set; }

    public int Deleted { get; set; }

    public int Messages { get; set; }

    public long TotalSucceeded { get; set; }

    public long TotalFailed { get; set; }

    public long TotalDeleted { get; set; }

    public long TotalCreated { get; set; }

    /// <summary>Records dropped by the outbound adapter recording pipeline in the last 24h (§8.19); a health signal.</summary>
    public long AdapterRecordsDropped { get; set; }

    /// <summary>Records dropped by the inbound endpoint recording pipeline in the last 24h (§8.21).</summary>
    public long EndpointRecordsDropped { get; set; }

    /// <summary>Client (browser) events dropped by the ingest pipeline in the last 24h (§8.27).</summary>
    public long ClientRecordsDropped { get; set; }

    /// <summary>Bridge send samples dropped by the send-stats recorder in the last 24h (#441); the Bridges page loses a count, never a send.</summary>
    public long BridgeRecordsDropped { get; set; }

    public int Batches { get; set; }

    public int BatchesProcessing { get; set; }

    public int BatchesCompleted { get; set; }

    public int BatchesFailed { get; set; }

    public int BatchesAwaiting { get; set; }

    public int BatchesDeleted { get; set; }

    public int MessagesEnqueued { get; set; }

    public int MessagesProcessing { get; set; }

    public int MessagesCompleted { get; set; }

    public int MessagesFailed { get; set; }

    public string? DatabaseConnection { get; set; }

    /// <summary>
    /// Job types the registered servers found unfinished jobs of at their start and cannot run (#558), by type; empty
    /// when none. Each server counted once, when it started: the counts are not kept up to date.
    /// </summary>
    public List<UnhandledJobTypeModel> UnhandledJobTypes { get; set; } = [];
}
