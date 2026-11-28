using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> tenant)
    {
        tenant.HasKey(t => t.Id);
        tenant.Property(t => t.Slug).HasMaxLength(63);
        tenant.HasIndex(t => t.Slug).IsUnique();
        tenant.Property(t => t.Name).HasMaxLength(200);
        tenant.Property(t => t.ReleaseChannel).HasConversion<string>().HasMaxLength(16);
        tenant.Property(t => t.NotificationEmail).HasMaxLength(320);
    }
}
