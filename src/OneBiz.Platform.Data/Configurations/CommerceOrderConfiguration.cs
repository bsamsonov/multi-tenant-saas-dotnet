using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class CommerceOrderConfiguration : IEntityTypeConfiguration<CommerceOrder>
{
    public void Configure(EntityTypeBuilder<CommerceOrder> order)
    {
        order.HasKey(o => new { o.TenantId, o.OrderId });
        order.Property(o => o.OrderId).HasMaxLength(100);
        order.Property(o => o.Email).HasMaxLength(320);
        order.Property(o => o.CurrencyCode).HasMaxLength(3);
        order.Property(o => o.Total).HasPrecision(18, 4);
        order.Property(o => o.CustomerId).HasMaxLength(100);
        order.Property(o => o.CapturedAmount).HasPrecision(18, 4);
        order.Property(o => o.PaymentStatus)
            .HasConversion(status => ToDatabaseValue(status), value => FromDatabaseValue(value))
            .HasMaxLength(20);

        order.HasOne(o => o.Tenant)
            .WithMany()
            .HasForeignKey(o => o.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        order.HasIndex(o => new { o.TenantId, o.PlacedAt })
            .IsDescending(false, true)
            .HasDatabaseName("ix_commerce_orders_tenant_id_placed_at");

        order.HasIndex(o => new { o.TenantId, o.CustomerId })
            .HasDatabaseName("ix_commerce_orders_tenant_id_customer_id");
    }

    private static string ToDatabaseValue(CommercePaymentStatus status) => status switch
    {
        CommercePaymentStatus.Awaiting => "awaiting",
        CommercePaymentStatus.Captured => "captured",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown payment status."),
    };

    private static CommercePaymentStatus FromDatabaseValue(string value) => value switch
    {
        "awaiting" => CommercePaymentStatus.Awaiting,
        "captured" => CommercePaymentStatus.Captured,
        _ => throw new InvalidOperationException($"Unknown payment status '{value}'."),
    };
}
