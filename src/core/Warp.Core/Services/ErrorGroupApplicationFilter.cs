using Microsoft.EntityFrameworkCore;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Services;

/// <summary>
/// The issues of an application (§8.29): the groups it had first (<see cref="ErrorGroup.Application"/>), and the client
/// groups its frontend has a stored error of, which another application may have had first. One rule for the Issues list
/// and a frontend's overview, so the overview's issue count is the list's total. Each client group costs one seek on the
/// <c>(Application, Fingerprint, Timestamp)</c> index of the client events; the groups are capped by
/// <c>MaxDistinctErrorGroups</c>. Browser data may hold another spelling of the name than a process (§8.23), so the client
/// groups are matched by the frontend's stored name and all others by the name asked for.
/// </summary>
internal static class ErrorGroupApplicationFilter
{
    public static async Task<IQueryable<ErrorGroup>> ApplyAsync(DbContext context, IQueryable<ErrorGroup> groups, string application, string frontend, List<string> inAppDenylist, CancellationToken ct)
    {
        var events = context.Set<ClientEventLog>();
        var missing = await ClientErrorFingerprints.LoadMissingAsync(context, frontend, inAppDenylist, ct);
        if (missing.Count == 0)
        {
            return groups.Where(x =>
                (x.Source != ErrorSource.Client && x.Application == application)
                || (x.Source == ErrorSource.Client
                    && (x.Application == frontend || events.Any(y => y.Application == frontend && y.Fingerprint == x.Fingerprint))));
        }

        var recomputed = missing.Values
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // One parameter for the whole list: a parameter per fingerprint makes SQL Server compile a new statement (§8.35).
        return groups.Where(x =>
            (x.Source != ErrorSource.Client && x.Application == application)
            || (x.Source == ErrorSource.Client
                && (x.Application == frontend
                    || events.Any(y => y.Application == frontend && y.Fingerprint == x.Fingerprint)
                    || EF.Parameter(recomputed).Contains(x.Fingerprint))));
    }

    /// <summary>
    /// The frontend's stored name for any spelling of it: that of its events, or of its issues, which outlive them.
    /// </summary>
    public static async Task<string> FindFrontendAsync(DbContext context, string application, CancellationToken ct)
    {
        if (await ClientApplicationReader.FindStoredName(context, application, ct) is { } stored)
        {
            return stored;
        }

        var names = await context.Set<ErrorGroup>()
            .AsNoTracking()
            .Where(x => x.Source == ErrorSource.Client)
            .Where(x => x.Application != null)
            .Select(x => x.Application!)
            .Distinct()
            .ToListAsync(ct);

        return ClientApplicationReader.FindName(names, application) ?? application;
    }
}
