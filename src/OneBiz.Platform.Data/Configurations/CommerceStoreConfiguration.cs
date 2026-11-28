using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class CommerceStoreConfiguration : IEntityTypeConfiguration<CommerceStore>
{
    public void Configure(EntityTypeBuilder<CommerceStore> store)
    {
        store.HasKey(s => s.TenantId);
        store.Property(s => s.Url).HasMaxLength(200);
        store.Property(s => s.PublishableKey).HasMaxLength(200);

        store.HasOne(s => s.Tenant)
            .WithOne(t => t.CommerceStore)
            .HasForeignKey<CommerceStore>(s => s.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
