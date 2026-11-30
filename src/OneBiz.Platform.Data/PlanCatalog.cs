using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data;

/// <summary>The plans from the README (illustrative prices). Seeded into the plans table by a migration.</summary>
public static class PlanCatalog
{
    public const string Free = "free";
    public const string Growth = "growth";
    public const string Pro = "pro";
    public const string Business = "business";
    public const string Enterprise = "enterprise";

    private static readonly string[] FreeModules = [Modules.Crm, Modules.Commerce];
    private static readonly string[] GrowthModules = [.. FreeModules, Modules.Inventory, Modules.Website];
    private static readonly string[] ProModules = [.. GrowthModules, Modules.Integrations, Modules.Reports];
    private static readonly string[] BusinessModules = [.. ProModules, Modules.CustomRoles];
    private static readonly string[] EnterpriseModules = [.. BusinessModules, Modules.PublicApi, Modules.DataImport];

    public static IReadOnlyList<Plan> All { get; } =
    [
        new() { Code = Free, Name = "Free", MonthlyPrice = 0m, TransactionFeePercent = 2.0m, MaxUsers = 1, Modules = [.. FreeModules], SortOrder = 1 },
        new() { Code = Growth, Name = "Growth", MonthlyPrice = 19m, TransactionFeePercent = 1.0m, MaxUsers = 5, Modules = [.. GrowthModules], SortOrder = 2 },
        new() { Code = Pro, Name = "Pro", MonthlyPrice = 69m, TransactionFeePercent = 0.5m, MaxUsers = 20, Modules = [.. ProModules], SortOrder = 3 },
        new() { Code = Business, Name = "Business", MonthlyPrice = 149m, TransactionFeePercent = 0.3m, MaxUsers = 50, Modules = [.. BusinessModules], SortOrder = 4 },
        new() { Code = Enterprise, Name = "Enterprise", MonthlyPrice = 0m, TransactionFeePercent = 0m, MaxUsers = null, Modules = [.. EnterpriseModules], SortOrder = 5 },
    ];
}
