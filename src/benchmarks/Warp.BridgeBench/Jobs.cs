using Microsoft.EntityFrameworkCore;
using Warp.Core.Handlers;

namespace Warp.BridgeBench;

/// <summary>The application's DbContext, as a host would have one. It declares nothing; <c>AddWarp</c> adds Warp's tables.</summary>
public sealed class BenchContext(DbContextOptions<BenchContext> options) : DbContext(options);

/// <summary>What a listener receives: every message on the benchmark queue is one (<c>Receive&lt;BenchEvent&gt;()</c>).</summary>
public sealed class BenchEvent : IJob
{
    public int Index { get; set; }

    public string Payload { get; set; } = string.Empty;
}

/// <summary>An empty handler: the receive benchmark measures the bridge and Warp, never the handler.</summary>
public sealed class BenchEventHandler : IJobHandler<BenchEvent>
{
    public Task HandleAsync(BenchEvent message, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The plain-Warp baseline: an ordinary job with an empty handler.</summary>
public sealed class NoopJob : IJob
{
    public int Index { get; set; }

    public string Payload { get; set; } = string.Empty;
}

public sealed class NoopJobHandler : IJobHandler<NoopJob>
{
    public Task HandleAsync(NoopJob message, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Sent through the bridge: its handler is the bridge's send (<c>Send&lt;BenchSend&gt;()</c>), so it has none here.</summary>
public sealed class BenchSend : IJob
{
    public int Index { get; set; }

    public string Payload { get; set; } = string.Empty;
}

public static class Payloads
{
    // About the size of a small integration event; the same for every arm.
    public static readonly string Body = new('x', 200);
}
