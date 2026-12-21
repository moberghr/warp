using System.Data.Common;

namespace Warp.Tests.Helpers;

// What a provider throws for a failure worth retrying (a command timeout, a dropped connection): a DbException that
// says it is transient, as NpgsqlException does for an I/O error or a timeout.
internal sealed class InjectedTransientDbException : DbException
{
    public InjectedTransientDbException()
        : base("Injected: the connection was reset")
    {
    }

    public InjectedTransientDbException(string message)
        : base(message)
    {
    }

    public InjectedTransientDbException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InjectedTransientDbException(string message, int errorCode)
        : base(message, errorCode)
    {
    }

    public override bool IsTransient => true;
}
