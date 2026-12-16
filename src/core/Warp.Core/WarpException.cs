namespace Warp.Core;

public sealed class WarpException : Exception
{
    public WarpException(string message)
        : base(message)
    {
    }

    public WarpException()
        : base()
    {
    }

    public WarpException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
