namespace Warp.Core.Bridging;

// Registration-time checks for the bridge retention settings on WarpConfiguration. Called by AddWarp and AddWarpServer
// after the two-builder merge (§2.5), beside the webhook checks.
internal static class BridgeConfigurationValidation
{
    internal static void Validate(WarpConfiguration configuration)
    {
        // The inbox retention is the duplicate-suppression window: zero would sweep the rows that recognise a redelivery.
        if (configuration.ReceivedMessageRetention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"ReceivedMessageRetention must be greater than zero (was {configuration.ReceivedMessageRetention}).");
        }

        if (configuration.SentMessageRetention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"SentMessageRetention must be greater than zero (was {configuration.SentMessageRetention}).");
        }
    }
}
