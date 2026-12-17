using Microsoft.EntityFrameworkCore;

namespace Warp.Core.Data;

// The classifier of a process whose provider registers none (a custom provider): it recognises no error, so a command
// that needs one (JobCommandService's deadlock retry) acts as if the error were not transient. Used where a service
// takes a classifier but worked without a provider's before; never registered, so the services that read "no
// classifier" as null keep doing so.
internal sealed class UnclassifiedDatabaseErrors : IDatabaseExceptionClassifier
{
    public static readonly UnclassifiedDatabaseErrors Instance = new();

    private UnclassifiedDatabaseErrors()
    {
    }

    public bool IsUniqueConstraintViolation(DbUpdateException ex) => false;

    public bool IsTransientDeadlock(Exception ex) => false;
}
