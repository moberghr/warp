namespace Warp.Core.Bridging;

// The listener names registered so far on one service collection. A listener's name is its background service's
// name (and its row on the Bridges page), so two listeners with one name would share a service.
internal sealed class BridgeListenerNames
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    public void Add(string name)
    {
        if (!_names.Add(name))
        {
            throw new InvalidOperationException(
                $"Two bridge listeners are named '{name}' (by default a listener is named after its queue's last address segment). "
                + "Each listener runs as a background service of that name: set Name on one of them to tell them apart.");
        }
    }
}
