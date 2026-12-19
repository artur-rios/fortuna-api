using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class SubscriptionMap : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> builder)
    {
        builder.ToTable("subscription");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.UserId).IsRequired();
        builder.Property(item => item.Source).IsRequired();
        builder.Property(item => item.Plan).IsRequired();
        builder.Property(item => item.Period);
        builder.Property(item => item.State).IsRequired();
        builder.Property(item => item.CurrentPeriodEndsAt);
        builder.Property(item => item.CancelsAtPeriodEnd).IsRequired();
        builder.Property(item => item.ScheduledPlan);
        builder.Property(item => item.ScheduledPeriod);
        builder.Property(item => item.ScheduledAt);
        builder.Property(item => item.ProviderSubscriptionId).HasMaxLength(200);
        builder.Property(item => item.ProviderCustomerId).HasMaxLength(200);
        builder.Property(item => item.EndedAt);
        builder.Property(item => item.DataDeletesAt);
        builder.Property(item => item.DataDeletedAt);
        builder.Property(item => item.EndEmailSentAt);
        builder.Property(item => item.WarningEmailSentAt);
        builder.Property(item => item.LastEventAt);
        builder.Property(item => item.UpdatedAt).IsRequired().IsConcurrencyToken();
        builder.HasIndex(item => item.UserId).IsUnique();
        // The ledger finds the profile of an event that carries no reference by the subscription it holds.
        builder.HasIndex(item => item.ProviderSubscriptionId);
        builder.HasOne<UserProfile>()
            .WithOne()
            .HasForeignKey<Subscription>(item => item.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
