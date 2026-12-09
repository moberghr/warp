namespace Warp.Core;

// The "Created" JobLog text for a queue, built once per queue in a row and shared by the rows staged after it: a host
// that stages many jobs on one context kept one copy of the same 30-odd characters per job until the save. Not
// thread-safe, like the context the staging goes to; the stored text is unchanged.
internal sealed class CreatedLogMessage
{
    private string? _queue;
    private string? _message;

    public string For(string queue)
    {
        if (_message is null || !string.Equals(queue, _queue, StringComparison.Ordinal))
        {
            _message = $"Job created in queue \"{queue}\"";
            _queue = queue;
        }

        return _message;
    }
}
