using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class SyncAccountMap : IEntityTypeConfiguration<SyncAccount>
{
    public void Configure(EntityTypeBuilder<SyncAccount> builder)
    {
        builder.ToTable("sync_account");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.UserId);
        builder.Property(item => item.LastSequence).IsRequired();
        builder.Property(item => item.RemovedThrough).IsRequired();
        builder.HasIndex(item => item.UserId).IsUnique().AreNullsDistinct(false);
        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(item => item.UserId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
