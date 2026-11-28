using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class TenantNotificationSettingsConfiguration : IEntityTypeConfiguration<TenantNotificationSettings>
{
    public void Configure(EntityTypeBuilder<TenantNotificationSettings> settings)
    {
        settings.HasKey(s => s.TenantId);
        settings.Property(s => s.Email).HasMaxLength(320);

        settings.HasOne(s => s.Tenant)
            .WithMany()
            .HasForeignKey(s => s.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
