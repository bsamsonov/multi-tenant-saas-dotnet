using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class CommercePendingCaptureConfiguration : IEntityTypeConfiguration<CommercePendingCapture>
{
    public void Configure(EntityTypeBuilder<CommercePendingCapture> capture)
    {
        capture.HasKey(c => new { c.TenantId, c.PaymentId });
        capture.Property(c => c.OrderId).HasMaxLength(100);
        capture.Property(c => c.PaymentId).HasMaxLength(100);
        capture.Property(c => c.Amount).HasPrecision(18, 4);
        capture.Property(c => c.CurrencyCode).HasMaxLength(3);

        capture.HasOne(c => c.Tenant)
            .WithMany()
            .HasForeignKey(c => c.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        capture.HasIndex(c => new { c.TenantId, c.OrderId });
    }
}
