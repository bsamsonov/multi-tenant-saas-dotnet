using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data.Configurations;

internal sealed class PlanConfiguration : IEntityTypeConfiguration<Plan>
{
    public void Configure(EntityTypeBuilder<Plan> plan)
    {
        plan.HasKey(p => p.Code);
        plan.Property(p => p.Code).HasMaxLength(32);
        plan.Property(p => p.Name).HasMaxLength(64);
        plan.Property(p => p.MonthlyPrice).HasPrecision(10, 2);
        plan.Property(p => p.TransactionFeePercent).HasPrecision(5, 2);

        // Maps to a PostgreSQL text[] column.
        plan.Property(p => p.Modules);

        plan.HasData(PlanCatalog.All);
    }
}
