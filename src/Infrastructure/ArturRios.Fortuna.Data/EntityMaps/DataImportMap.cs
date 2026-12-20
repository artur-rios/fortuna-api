using ArturRios.Fortuna.Domain.Exports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Fortuna.Data.EntityMaps;

public sealed class DataImportMap : IEntityTypeConfiguration<DataImport>
{
    public void Configure(EntityTypeBuilder<DataImport> builder)
    {
        builder.ToTable("data_import", table =>
        {
            table.HasCheckConstraint("ck_data_import_mode", "mode BETWEEN 1 AND 2");
            table.HasCheckConstraint("ck_data_import_status", "status BETWEEN 1 AND 4");
            table.HasCheckConstraint("ck_data_import_attempts", "attempts >= 0");
        });
        builder.HasKey(import => import.Id);
        builder.Property(import => import.PublicId).IsRequired();
        builder.Property(import => import.UserId).IsRequired();
        builder.Property(import => import.BackgroundJobId).IsRequired();
        builder.Property(import => import.Mode).IsRequired();
        builder.Property(import => import.Status).IsRequired();
        builder.Property(import => import.StorageKey).HasMaxLength(500).IsRequired();
        builder.Property(import => import.CountsJson).HasColumnType("jsonb");
        builder.Property(import => import.Reason).HasMaxLength(1000);
        builder.Property(import => import.Attempts).IsRequired();
        builder.Property(import => import.Billed).IsRequired();
        builder.Property(import => import.CreatedAt).IsRequired();
        builder.Property(import => import.UpdatedAt).IsRequired();
        builder.Property(import => import.ExpiresAt);
        builder.HasIndex(import => import.PublicId).IsUnique();
        builder.HasIndex(import => import.BackgroundJobId).IsUnique();
        builder.HasIndex(import => new { import.UserId, import.CreatedAt });
        builder.HasOne(import => import.User)
            .WithMany()
            .HasForeignKey(import => import.UserId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(import => import.BackgroundJob)
            .WithOne()
            .HasForeignKey<DataImport>(import => import.BackgroundJobId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
