using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class SyncSupersededMap : IEntityTypeConfiguration<SyncSuperseded>
{
    public void Configure(EntityTypeBuilder<SyncSuperseded> builder)
    {
        builder.ToTable("sync_superseded");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.UserId).IsRequired();
        builder.Property(item => item.ReplayId).HasMaxLength(36).IsRequired();
        builder.Property(item => item.DeviceId).IsRequired();
        builder.Property(item => item.ServerId).IsRequired();
        builder.Property(item => item.CreatedAt).IsRequired();
        builder.HasIndex(item => new { item.UserId, item.ReplayId, item.DeviceId }).IsUnique();
        builder.HasIndex(item => item.CreatedAt);
        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(item => item.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
