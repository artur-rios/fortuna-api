using ArturRios.Fortuna.Domain.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class PluggyItemDeletionMap : IEntityTypeConfiguration<PluggyItemDeletion>
{
    public void Configure(EntityTypeBuilder<PluggyItemDeletion> builder)
    {
        builder.ToTable("pluggy_item_deletion");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.ExternalReference).HasMaxLength(200).IsRequired();
        builder.Property(item => item.RequestedAt).IsRequired();
        builder.Property(item => item.CompletedAt);
        builder.Property(item => item.Attempts).IsRequired();
        builder.HasIndex(item => item.CompletedAt);
    }
}
