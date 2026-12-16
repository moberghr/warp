namespace Warp.Core.Models;

/// <summary>
/// What is known about an application's browser side (§8.23/§8.27): the frontend that reports through client
/// observability under an ingest key mapped to this application's name. A browser has no instances, heartbeat, CPU or
/// memory, so this carries what its stored events say instead. Read from the raw <c>ClientEventLog</c> rows only, so it
/// is absent when the application has none: never sent any, all past <c>ClientEventLogRetention</c>, or
/// <c>o.Sink = Otel</c>.
/// </summary>
public sealed class ClientApplicationModel
{
    /// <summary>
    /// The name the frontend's events are stored under: its pages (client events, overview, issues) are found by it. It
    /// can differ from the application's name in case only: a data-app name is stored in lowercase.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>When Warp last received an event from this application (server time, not the browser's clock).</summary>
    public DateTime LastEventAt { get; init; }

    /// <summary>
    /// True when <see cref="LastEventAt"/> is within <see cref="LiveWindowSeconds"/> of "now". False means quiet, not
    /// down: a frontend nobody is using sends nothing.
    /// </summary>
    public bool IsLive { get; init; }

    /// <summary>The window behind <see cref="IsLive"/>, so a page left open can re-derive it.</summary>
    public int LiveWindowSeconds { get; init; }

    /// <summary>The window <see cref="EventCount"/> and <see cref="ErrorCount"/> cover, ending now.</summary>
    public int CountWindowSeconds { get; init; }

    /// <summary>Events of every type in the count window, errors included.</summary>
    public int EventCount { get; init; }

    /// <summary>Error events in the count window.</summary>
    public int ErrorCount { get; init; }

    /// <summary>
    /// True when the window holds more events than one read counts: both counts then cover its newest
    /// <see cref="EventCount"/> events only, so they are lower bounds.
    /// </summary>
    public bool CountsAreCapped { get; init; }

    /// <summary>
    /// The releases (the script's <c>data-release</c>) in the application's latest events, most recently seen first, at
    /// most five. Sent by the browser, so not trusted: they are not deploys.
    /// </summary>
    public IReadOnlyList<string> Releases { get; init; } = [];
}
