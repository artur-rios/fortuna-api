using ArturRios.Fortuna.Domain.Billing;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class BillingEventMap : IEntityTypeConfiguration<BillingEvent>
{
    public void Configure(EntityTypeBuilder<BillingEvent> builder)
    {
        builder.ToTable("billing_event");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Provider).HasMaxLength(50).IsRequired();
        builder.Property(item => item.ProviderEventId).HasMaxLength(200).IsRequired();
        builder.Property(item => item.EventType).HasMaxLength(100).IsRequired();
        builder.Property(item => item.OccurredAt).IsRequired();
        builder.Property(item => item.ReceivedAt).IsRequired();
        builder.Property(item => item.UserId);
        builder.Property(item => item.Applied).IsRequired();
        builder.HasIndex(item => new { item.Provider, item.ProviderEventId }).IsUnique();
        builder.HasIndex(item => item.UserId);
        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(item => item.UserId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
