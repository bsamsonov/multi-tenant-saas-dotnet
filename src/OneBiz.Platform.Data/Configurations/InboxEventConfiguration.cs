using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class InboxEventConfiguration : IEntityTypeConfiguration<InboxEvent>
{
    public void Configure(EntityTypeBuilder<InboxEvent> inbox)
    {
        inbox.HasKey(e => new { e.TenantId, e.EventId });
        inbox.Property(e => e.Type).HasMaxLength(100);

        inbox.HasOne(e => e.Tenant)
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
