using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class CommissionEntryConfiguration : IEntityTypeConfiguration<CommissionEntry>
{
    public void Configure(EntityTypeBuilder<CommissionEntry> entry)
    {
        entry.HasKey(e => e.Id);
        entry.Property(e => e.PaymentId).HasMaxLength(100);
        entry.Property(e => e.OrderId).HasMaxLength(100);
        entry.Property(e => e.CurrencyCode).HasMaxLength(3);
        entry.Property(e => e.CapturedAmount).HasPrecision(19, 4);
        entry.Property(e => e.PlanCode).HasMaxLength(32);
        entry.Property(e => e.RatePercent).HasPrecision(5, 2);
        entry.Property(e => e.CommissionAmount).HasPrecision(19, 4);

        entry.HasOne(e => e.Tenant)
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        // One ledger entry per source event per tenant, guarding against duplicate recording.
        entry.HasIndex(e => new { e.TenantId, e.SourceEventId })
            .IsUnique();

        entry.HasIndex(e => new { e.TenantId, e.Period });
    }
}
