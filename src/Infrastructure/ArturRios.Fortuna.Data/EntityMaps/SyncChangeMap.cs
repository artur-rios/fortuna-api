using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class SyncChangeMap : IEntityTypeConfiguration<SyncChange>
{
    /// <summary>The unique index that gives a record one journal row; the writer upserts against it.</summary>
    public const string RecordIndex = "ux_sync_change_record";

    public void Configure(EntityTypeBuilder<SyncChange> builder)
    {
        builder.ToTable("sync_change");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.UserId);
        builder.Property(item => item.Resource).HasMaxLength(50).IsRequired();
        builder.Property(item => item.PublicId).IsRequired();
        builder.Property(item => item.Sequence).IsRequired();
        builder.Property(item => item.Kind).IsRequired();
        builder.Property(item => item.ReplayId).HasMaxLength(36);
        builder.Property(item => item.ChangedAt).IsRequired();
        builder.HasIndex(item => new { item.UserId, item.Resource, item.PublicId })
            .HasDatabaseName(RecordIndex)
            .IsUnique()
            .AreNullsDistinct(false);
        builder.HasIndex(item => new { item.UserId, item.Sequence });
        builder.HasIndex(item => new { item.UserId, item.ReplayId });
        builder.HasIndex(item => new { item.Kind, item.ChangedAt });
        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(item => item.UserId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
