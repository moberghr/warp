using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Services;

/// <summary>
/// The issues of an application (§8.29): the groups it had first (<see cref="ErrorGroup.Application"/>), and the client
/// groups its frontend has a stored error of, which another application may have had first. One rule for the Issues list
/// and a frontend's overview, so the overview's issue count is the list's total. Each client group costs one seek on the
/// <c>(Application, Fingerprint, Timestamp)</c> index of the client events; the groups are capped by
/// <c>MaxDistinctErrorGroups</c>.
/// </summary>
internal static class ErrorGroupApplicationFilter
{
    public static async Task<IQueryable<ErrorGroup>> ApplyAsync(DbContext context, IQueryable<ErrorGroup> groups, string application, List<string> inAppDenylist, CancellationToken ct)
    {
        var events = context.Set<ClientEventLog>();
        var missing = await ClientErrorFingerprints.LoadMissingAsync(context, application, inAppDenylist, ct);
        if (missing.Count == 0)
        {
            return groups.Where(x =>
                x.Application == application
                || (x.Source == ErrorSource.Client && events.Any(y => y.Application == application && y.Fingerprint == x.Fingerprint)));
        }

        var recomputed = missing.Values
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // One parameter for the whole list: a parameter per fingerprint makes SQL Server compile a new statement (§8.35).
        return groups.Where(x =>
            x.Application == application
            || (x.Source == ErrorSource.Client && events.Any(y => y.Application == application && y.Fingerprint == x.Fingerprint))
            || (x.Source == ErrorSource.Client && EF.Parameter(recomputed).Contains(x.Fingerprint)));
    }
}
