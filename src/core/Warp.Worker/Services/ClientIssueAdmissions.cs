namespace Warp.Worker.Services;

// How many new client issues each application may open per minute (§8.29, MaxNewClientIssuesPerMinute), so the new
// issues of a burst of new error names are spread over minutes rather than taken in one pass. Fixed
// one-minute windows on the database clock the aggregator passes in. One per server process: a pass runs on the
// server holding the lease, so the limit is per server, and a window admitted by a pass that rolls back stays spent
// (it errs to admitting less). Only applications that passed the application cap reach it; expired windows are
// dropped when the table grows past that, so it stays small.
internal sealed class ClientIssueAdmissions
{
    private const int PruneAbove = 256;

    private readonly Dictionary<string, Window> _windows = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAdmit(string application, DateTime now, int perMinute)
    {
        if (perMinute <= 0)
        {
            return true;
        }

        lock (_windows)
        {
            if (!_windows.TryGetValue(application, out var window) || now - window.Start >= TimeSpan.FromMinutes(1) || now < window.Start)
            {
                if (_windows.Count >= PruneAbove)
                {
                    Prune(now);
                }

                window = new Window { Start = now };
                _windows[application] = window;
            }

            if (window.Count >= perMinute)
            {
                return false;
            }

            window.Count++;

            return true;
        }
    }

    private void Prune(DateTime now)
    {
        foreach (var key in _windows.Where(x => now - x.Value.Start >= TimeSpan.FromMinutes(1)).Select(x => x.Key).ToList())
        {
            _windows.Remove(key);
        }
    }

    private sealed class Window
    {
        public DateTime Start { get; init; }

        public int Count { get; set; }
    }
}
