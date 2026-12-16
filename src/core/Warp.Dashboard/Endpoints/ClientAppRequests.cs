using Microsoft.AspNetCore.Http;
using Warp.Core.Models;

namespace Warp.Dashboard.Endpoints;

public sealed record ClientAppCreateRequest(string? Name, IReadOnlyList<string>? AllowedOrigins = null, string? IngestUrl = null);

public sealed record ClientAppSettingsRequest(IReadOnlyList<string>? AllowedOrigins = null, string? IngestUrl = null);

public sealed record ClientAppKeyCreateRequest(string? Label = null);

internal static class ClientAppRequests
{
    public static IResult ToResult(ClientAppWriteResult result) => result.Status switch
    {
        ClientAppWriteStatus.Done => Results.Ok(new { id = result.Id }),
        ClientAppWriteStatus.NotFound => Results.NotFound(new { error = result.Error }),
        ClientAppWriteStatus.NameTaken => Results.Conflict(new { error = result.Error }),
        _ => Results.BadRequest(new { error = result.Error }),
    };
}
