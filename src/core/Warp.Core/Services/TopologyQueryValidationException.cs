namespace Warp.Core.Services;

/// <summary>A topology request the service rejects as invalid; the dashboard maps it to a 400.</summary>
public sealed class TopologyQueryValidationException : ArgumentException
{
    public TopologyQueryValidationException()
    {
    }

    public TopologyQueryValidationException(string message)
        : base(message)
    {
    }

    public TopologyQueryValidationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TopologyQueryValidationException(string message, string paramName)
        : base(message, paramName)
    {
    }

    public TopologyQueryValidationException(string message, string paramName, Exception innerException)
        : base(message, paramName, innerException)
    {
    }
}
