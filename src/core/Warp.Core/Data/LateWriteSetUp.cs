using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Warp.Core.Data;

// Makes ready a context that may have to write after the host's service provider is disposed (#446): the completion
// a host's stop writes for a handler that outlived it, and a webhook attempt's outcome.
internal static class LateWriteSetUp
{
    // EF builds a context's services, and one logger per category, on first use, from the host's provider and its
    // logger factory, which throw once disposed. So all that a later write can need is made now; no database call.
    public static void Prepare(DbContext context)
    {
        _ = context.Model;

        // Commands and transactions: context.Database resolves its services, a command logger among them, on its first call.
        _ = ((IDatabaseFacadeDependenciesAccessor)context.Database).Dependencies;
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Infrastructure>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Connection>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Transaction>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Database.Command>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Query>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.ChangeTracking>>();
        _ = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Update>>();
    }
}
