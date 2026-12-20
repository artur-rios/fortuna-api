using ArturRios.Fortuna.Domain.Sync;
using ArturRios.Fortuna.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class ReplayReceiptMap : IEntityTypeConfiguration<ReplayReceipt>
{
    public void Configure(EntityTypeBuilder<ReplayReceipt> builder)
    {
        builder.ToTable("replay_receipt");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.UserId).IsRequired();
        builder.Property(item => item.ReplayId).HasMaxLength(36).IsRequired();
        builder.Property(item => item.Status);
        builder.Property(item => item.HeadersJson).HasColumnType("jsonb");
        builder.Property(item => item.Body).HasColumnType("bytea");
        builder.Property(item => item.CreatedAt).IsRequired();
        builder.Property(item => item.CompletedAt);
        builder.HasIndex(item => new { item.UserId, item.ReplayId }).IsUnique();
        builder.HasIndex(item => item.CreatedAt);
        builder.HasOne<UserProfile>()
            .WithMany()
            .HasForeignKey(item => item.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
