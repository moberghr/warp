namespace Warp.Core.Webhooks;

// The ExpireAt written by whatever restarts a delivery's attempt numbering (a redeliver, a parked release). An attempt
// recognises its own row by (AttemptCount, ExpireAt), so a restart must always change ExpireAt: later than the stored
// one, also when the clock stood still or went back, or the retention became shorter. Whole microseconds, the coarsest
// step a supported database stores (PostgreSQL): two values that differ here still differ once written.
internal static class WebhookDeliveryExpiry
{
    private static readonly TimeSpan Step = TimeSpan.FromMicroseconds(1);

    internal static DateTime Restart(DateTime expireAt, DateTime? stored)
    {
        var rounded = expireAt.AddTicks(-(expireAt.Ticks % Step.Ticks));

        return stored is { } current && rounded <= current ? current + Step : rounded;
    }
}
