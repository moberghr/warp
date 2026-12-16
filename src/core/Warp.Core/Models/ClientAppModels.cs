namespace Warp.Core.Models;

/// <summary>The frontend applications managed in the dashboard, and what the answering process knows from code (§8.27).</summary>
public sealed class ClientAppsModel
{
    public IReadOnlyList<ClientAppModel> Apps { get; init; } = [];

    /// <summary>
    /// Keys registered with <c>o.AddIngestKey(...)</c> in the process that answers. Read-only here, and empty when only
    /// another process registers them: they are not stored.
    /// </summary>
    public IReadOnlyList<ClientAppCodeKeyModel> CodeKeys { get; init; } = [];

    /// <summary><c>WarpClientObservabilityOptions.PublicIngestUrl</c> of the answering process: the URL for an application that has none of its own.</summary>
    public string? PublicIngestUrl { get; init; }

    /// <summary>
    /// The ingest path configured in the answering process, or null when it does not record client events. Something to
    /// suggest to the operator, never a fact: the endpoint may be mapped elsewhere or reached under another origin.
    /// </summary>
    public string? SuggestedIngestPath { get; init; }
}

public sealed class ClientAppModel
{
    public int Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public string? IngestUrl { get; init; }

    public DateTime CreatedAt { get; init; }

    public string CreatedBy { get; init; } = string.Empty;

    /// <summary>Newest first, disabled ones included.</summary>
    public IReadOnlyList<ClientAppKeyModel> Keys { get; init; } = [];
}

public sealed class ClientAppKeyModel
{
    public int Id { get; init; }

    /// <summary>The whole key. It is public: it ships in the browser bundle and can only write.</summary>
    public string Key { get; init; } = string.Empty;

    public string? Label { get; init; }

    public DateTime CreatedAt { get; init; }

    public string CreatedBy { get; init; } = string.Empty;

    /// <summary>Null while the key is enabled.</summary>
    public DateTime? DisabledAt { get; init; }

    public string? DisabledBy { get; init; }

    /// <summary>When the key was last accepted, to about a minute; null = never.</summary>
    public DateTime? LastUsedAt { get; init; }
}

public sealed class ClientAppCodeKeyModel
{
    public string Application { get; init; } = string.Empty;

    public string Key { get; init; } = string.Empty;
}

/// <summary>The outcome of a write on a frontend application or key.</summary>
public enum ClientAppWriteStatus
{
    Done = 1,

    /// <summary>The application or key does not exist (any more).</summary>
    NotFound = 2,

    /// <summary>Another application has the name.</summary>
    NameTaken = 3,

    /// <summary>A value was refused; <see cref="ClientAppWriteResult.Error"/> says why.</summary>
    Invalid = 4,
}

public sealed class ClientAppWriteResult
{
    public ClientAppWriteStatus Status { get; init; }

    /// <summary>The id of what was written.</summary>
    public int Id { get; init; }

    /// <summary>For the caller to show, when the write was refused.</summary>
    public string? Error { get; init; }
}
