namespace Warp.FaultSuite.Scenarios;

/// <summary>How a trial knows its fault hit the moment it aims at.</summary>
public enum LandingKind
{
    /// <summary>Checked during the trial, and it landed.</summary>
    Proven = 1,

    /// <summary>Checked during the trial, and it provably missed: the trial says nothing (MISSED).</summary>
    Missed = 2,

    /// <summary>Not checked, because the scenario cannot reach its fault without it landing; the reason says why.</summary>
    ByConstruction = 3,

    /// <summary>The fault does not exist on this database; nothing ran (N/A). The reason says why.</summary>
    NotApplicable = 4,
}

/// <summary>
/// Whether a trial's fault landed. Every scenario states one: checked (<see cref="Checked"/>), by construction, or
/// not applicable, the last two with a reason the report shows.
/// </summary>
public sealed record Landing
{
    private Landing(LandingKind kind, string? reason)
    {
        Kind = kind;
        Reason = reason;
    }

    public LandingKind Kind { get; }

    public string? Reason { get; }

    /// <summary>The scenario checked; <paramref name="landed"/> false means the fault provably missed.</summary>
    public static Landing Checked(bool landed) => new(landed ? LandingKind.Proven : LandingKind.Missed, null);

    public static Landing ByConstruction(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new Landing(LandingKind.ByConstruction, reason);
    }

    public static Landing NotApplicable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new Landing(LandingKind.NotApplicable, reason);
    }

    /// <summary>As the report's table shows it.</summary>
    public override string ToString() => Kind switch
    {
        LandingKind.Proven => "proven",
        LandingKind.Missed => "missed",
        LandingKind.ByConstruction => "by construction",
        _ => "n/a",
    };
}
