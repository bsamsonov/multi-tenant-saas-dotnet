using Microsoft.Extensions.Options;

namespace OneBiz.Platform.Crm;

/// <summary>
/// Thresholds that classify each tenant's customers into <c>new</c>, <c>repeat</c>, and <c>vip</c>
/// segments directly in SQL at query time.
/// </summary>
internal sealed class CrmOptions
{
    public const string Section = "Crm:Segments";

    public int RepeatMinOrders { get; set; } = 2;

    public int VipMinOrders { get; set; } = 5;

    /// <summary>Captured lifetime value in major currency units needed in any single currency to qualify as VIP.</summary>
    public decimal VipMinLifetimeValue { get; set; } = 500m;
}

/// <summary>
/// Validates <see cref="CrmOptions"/> at startup so contradictory thresholds cannot silently swallow a segment.
/// </summary>
internal sealed class CrmOptionsValidator : IValidateOptions<CrmOptions>
{
    public ValidateOptionsResult Validate(string? name, CrmOptions options)
    {
        List<string>? errors = null;

        if (options.RepeatMinOrders < 1)
        {
            (errors ??= []).Add($"{CrmOptions.Section}:RepeatMinOrders must be at least 1.");
        }

        if (options.VipMinOrders <= options.RepeatMinOrders)
        {
            (errors ??= []).Add($"{CrmOptions.Section}:VipMinOrders must be greater than RepeatMinOrders.");
        }

        if (options.VipMinLifetimeValue <= 0)
        {
            (errors ??= []).Add($"{CrmOptions.Section}:VipMinLifetimeValue must be greater than 0.");
        }

        return errors is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
