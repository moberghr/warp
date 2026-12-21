namespace Warp.Core.Models;

/// <summary>
/// A job type that registered servers found unfinished jobs of at their start and cannot run (#558): renamed or
/// removed by a deploy, left without a handler, or a routed message's handler class renamed or removed. A server that
/// claims such a job fails it.
/// </summary>
public sealed class UnhandledJobTypeModel
{
    /// <summary>The stored type name without its assembly part; the handler class's for <c>handler-not-found</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// True when the name was too long for the stored report and was cut: it is not the stored type name, so it finds no
    /// job.
    /// </summary>
    public bool NameCut { get; set; }

    /// <summary><c>job</c>, or <c>message</c> for a message not yet routed (the jobs-by-type list lists jobs only).</summary>
    public string Kind { get; set; } = "job";

    /// <summary><c>type-not-found</c>, <c>no-handler</c> or <c>handler-not-found</c>.</summary>
    public string Problem { get; set; } = string.Empty;

    /// <summary>The servers that cannot run it, each with what it found at its start.</summary>
    public List<UnhandledJobTypeServerModel> Servers { get; set; } = [];
}
