using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class CommerceCustomerConfiguration : IEntityTypeConfiguration<CommerceCustomer>
{
    public void Configure(EntityTypeBuilder<CommerceCustomer> customer)
    {
        customer.HasKey(c => new { c.TenantId, c.CustomerId });
        customer.Property(c => c.CustomerId).HasMaxLength(100);
        customer.Property(c => c.Email).HasMaxLength(320);

        customer.HasOne(c => c.Tenant)
            .WithMany()
            .HasForeignKey(c => c.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
