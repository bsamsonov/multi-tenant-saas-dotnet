namespace OneBiz.Platform.Data.Entities;

/// <summary>Product modules a plan can unlock. Values are stable identifiers used in the API and the gateway.</summary>
public static class Modules
{
    public const string Crm = "crm";
    public const string Commerce = "commerce";
    public const string Inventory = "inventory";
    public const string Website = "website";
    public const string Integrations = "integrations";
    public const string Reports = "reports";
    public const string CustomRoles = "custom-roles";
    public const string PublicApi = "public-api";
    public const string DataImport = "data-import";
}
