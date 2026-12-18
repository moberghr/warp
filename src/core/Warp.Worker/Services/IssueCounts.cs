using Warp.Core.Enums;

namespace Warp.Worker.Services;

// Stored issue counts for the aggregator's cardinality guard (§8.29): every source as a whole, and client issues per
// application as well (ErrorGroup.Application, the application that had the issue first; null counts as "").
internal sealed class IssueCounts
{
    private readonly Dictionary<ErrorSource, int> _bySource = [];
    private readonly Dictionary<string, int> _byClientApplication = new(StringComparer.OrdinalIgnoreCase);

    public int ClientApplications => _byClientApplication.Count;

    public void Add(ErrorSource source, string? application, int count)
    {
        _bySource[source] = _bySource.GetValueOrDefault(source) + count;
        if (source == ErrorSource.Client)
        {
            var app = application ?? string.Empty;
            _byClientApplication[app] = _byClientApplication.GetValueOrDefault(app) + count;
        }
    }

    public int ForSource(ErrorSource source) => _bySource.GetValueOrDefault(source);

    public bool TryGetClientApplication(string application, out int count) => _byClientApplication.TryGetValue(application, out count);
}
