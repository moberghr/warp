namespace Warp.Core.BackgroundServices;

// The service whose ExecuteAsync is running on this async flow. Set by the supervisor before it calls into the
// service, so two instances of one class (one category name) each get their own log rows.
internal static class BackgroundServiceLogContext
{
    private static readonly AsyncLocal<string?> _currentServiceName = new();

    public static string? CurrentServiceName
    {
        get => _currentServiceName.Value;
        set => _currentServiceName.Value = value;
    }
}
