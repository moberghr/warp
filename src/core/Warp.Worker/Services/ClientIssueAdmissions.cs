namespace Warp.Worker.Services;

// How many new client issues may be opened per minute (§8.29, MaxNewClientIssuesPerMinute), so the new issues of a
// burst of new error names are spread over minutes rather than taken in one pass. One fixed one-minute window for the
// client source as a whole, on the database clock the aggregator passes in: the page chooses its application name, so
// a window per application would be a window per name. One per server process: a pass runs on the server holding the
// lease, so the limit is per server, and a place admitted by a pass that rolls back stays spent (it errs to admitting
// less).
internal sealed class ClientIssueAdmissions
{
    private readonly Lock _gate = new();
    private DateTime _start;
    private int _count;

    public bool TryAdmit(DateTime now, int perMinute)
    {
        if (perMinute <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            if (now - _start >= TimeSpan.FromMinutes(1) || now < _start)
            {
                _start = now;
                _count = 0;
            }

            if (_count >= perMinute)
            {
                return false;
            }

            _count++;

            return true;
        }
    }
}
