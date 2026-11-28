using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class SubscriptionConfiguration : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> subscription)
    {
        subscription.HasKey(s => s.Id);
        subscription.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);

        subscription.HasOne(s => s.Tenant)
            .WithMany(t => t.Subscriptions)
            .HasForeignKey(s => s.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        subscription.HasOne(s => s.Plan)
            .WithMany()
            .HasForeignKey(s => s.PlanCode)
            .OnDelete(DeleteBehavior.Restrict);

        // One active subscription per tenant; ended ones are history.
        subscription.HasIndex(s => s.TenantId)
            .IsUnique()
            .HasFilter("status = 'Active'")
            .HasDatabaseName("ux_subscriptions_one_active_per_tenant");
    }
}
