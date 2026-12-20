using Microsoft.EntityFrameworkCore;
using Warp.Core.Entities;
using Warp.Core.Enums;

namespace Warp.Core.Services;

// A state filter whose state is only known at run time, sent as a LITERAL (rule 6.15). A captured variable becomes a
// SQL parameter, and SQL Server never uses a filtered index for a parameter: the Enqueued list and count then scanned
// the clustered index instead of reading the claim index (Enqueued only). A PostgreSQL generic plan has the same
// limit. There are seven states, so a plan per state costs nothing.
internal static class JobStateFilter
{
    public static IQueryable<Job> InState(this IQueryable<Job> jobs, State state)
        => jobs.Where(x => x.CurrentState == EF.Constant(state));
}
