namespace OneBiz.Platform.Data.Entities;

/// <summary>A price plan. Reference data, the same for all tenants, seeded by a migration.</summary>
public sealed class Plan
{
    public required string Code { get; init; }

    public required string Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    /// <summary>Commission on each order, in percent (1.0 = 1%).</summary>
    public decimal TransactionFeePercent { get; set; }

    /// <summary>Null means unlimited.</summary>
    public int? MaxUsers { get; set; }

    public List<string> Modules { get; set; } = [];

    public int SortOrder { get; set; }
}
