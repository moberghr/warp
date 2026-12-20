using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Data;

/// <summary>
/// Narrows the job table's indexes, and the job log's worker index, to the rows their readers look for (rule 6.15).
/// <para>
/// An update that changes an indexed column (every state transition does) writes a new entry into
/// EVERY index of the table, unless the index is partial and the new row falls outside it. A job is
/// inserted, claimed and finished: with whole indexes that was seven entries each time, twenty-one per
/// job, for indexes most of whose entries nobody reads. Narrowed, the claim index holds only Enqueued
/// rows, scheduled activation's only Scheduled rows, and the parent and expiry indexes only rows that
/// have a value. Measured on the load lab (10,000 jobs, dispatcher mode, PostgreSQL): WAL 3,777 to
/// 2,932 bytes per job, 78 to 58 buffer hits per job.
/// </para>
/// <para>
/// The filters are SQL, so they name the columns as the host's naming conventions left them (applied
/// as each property is declared, so known here). They quote them with double quotes, which both
/// databases accept: PostgreSQL always, SQL Server with QUOTED_IDENTIFIER on, which a filtered index
/// requires anyway. The readers state the same predicates as literals (the claim and scheduled
/// activation, rule 6.9) or imply them (<c>= @parent</c> implies <c>IS NOT NULL</c>), which is what lets
/// both databases use a partial index.
/// </para>
/// </summary>
internal static class WarpPartialIndexes
{
    public static void Apply(ModelBuilder modelBuilder)
    {
        var job = modelBuilder.Model.FindEntityType(typeof(Job));
        if (job == null)
        {
            return;
        }

        var jobLog = modelBuilder.Model.FindEntityType(typeof(JobLog));
        if (jobLog != null)
        {
            SetFilter(jobLog, WarpJobIndexes.WorkerLogIndexProperties, $"{QuotedColumn(jobLog, nameof(JobLog.WorkerId))} IS NOT NULL");
        }

        string Column(string property) => QuotedColumn(job, property);

        // The property lists are WarpJobIndexes', which the providers' online index helpers read back.
        var state = Column(nameof(Job.CurrentState));
        var properties = WarpJobIndexes.PartialIndexProperties;
        SetFilter(job, properties[0], $"{state} = {(int)State.Enqueued}");
        SetFilter(job, properties[1], $"{state} = {(int)State.Scheduled}");
        SetFilter(job, properties[2], $"{Column(nameof(Job.ParentJobId))} IS NOT NULL");
        SetFilter(job, properties[3], $"{Column(nameof(Job.ExpireAt))} IS NOT NULL");
    }

    private static string QuotedColumn(IMutableEntityType entity, string property) => $"\"{entity.FindProperty(property)!.GetColumnName()}\"";

    private static void SetFilter(IMutableEntityType entity, string[] properties, string filter)
    {
        var index = entity.GetIndexes()
            .SingleOrDefault(x => x.Properties.Select(y => y.Name).SequenceEqual(properties, StringComparer.Ordinal));

        // A host that removed one of Warp's indexes keeps its choice.
        index?.SetFilter(filter);
    }
}
