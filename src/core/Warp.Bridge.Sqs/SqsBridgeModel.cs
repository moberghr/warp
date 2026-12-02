using Microsoft.EntityFrameworkCore;

namespace Warp.Bridge.Sqs;

/// <summary>
/// The bridge's entities. <c>UseSqsBridge</c> and <c>AddSqsListener</c> contribute them through
/// <c>WarpConfiguration.EntityConfigurators</c>; call <see cref="ApplySqsBridgeModel"/> from
/// <c>OnModelCreating</c> when migrations are built without the Warp registration (design time).
/// </summary>
public static class SqsBridgeModel
{
    /// <summary>Adds the SQS inbox table to the model, under <paramref name="schema"/>.</summary>
    public static ModelBuilder ApplySqsBridgeModel(this ModelBuilder modelBuilder, string? schema)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        var inbox = modelBuilder.Entity<SqsInboxEntry>();
        inbox.HasKey(x => x.Id);
        inbox.Property(x => x.Id).ValueGeneratedNever();
        inbox.Property(x => x.ReceivedAt);
        inbox.HasIndex(x => x.ReceivedAt);
        inbox.Metadata.SetSchema(schema);

        return modelBuilder;
    }
}
