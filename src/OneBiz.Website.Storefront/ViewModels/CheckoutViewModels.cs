using System.ComponentModel.DataAnnotations;

namespace OneBiz.Website.Storefront.ViewModels;

/// <summary>The posted checkout form. The data annotations are the server-side validation; the messages are shown next to the fields.</summary>
public class CheckoutForm
{
    [Required(ErrorMessage = "Enter your email address.")]
    [StringLength(254, ErrorMessage = "The email address is too long.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    public string? Email { get; set; }

    [Required(ErrorMessage = "Enter your first name.")]
    [StringLength(80, ErrorMessage = "The first name is too long (80 characters at most).")]
    public string? FirstName { get; set; }

    [Required(ErrorMessage = "Enter your last name.")]
    [StringLength(80, ErrorMessage = "The last name is too long (80 characters at most).")]
    public string? LastName { get; set; }

    [Required(ErrorMessage = "Enter a phone number the courier can call.")]
    [StringLength(30, MinimumLength = 6, ErrorMessage = "Enter a phone number of 6 to 30 characters.")]
    [RegularExpression(@"^[0-9+()\-. ]+$", ErrorMessage = "Use digits, spaces and + ( ) - . only.")]
    public string? Phone { get; set; }

    [Required(ErrorMessage = "Enter your street address.")]
    [StringLength(200, ErrorMessage = "The address is too long (200 characters at most).")]
    public string? Address1 { get; set; }

    [Required(ErrorMessage = "Enter your city.")]
    [StringLength(100, ErrorMessage = "The city is too long (100 characters at most).")]
    public string? City { get; set; }

    [Required(ErrorMessage = "Enter your postal code.")]
    [StringLength(20, ErrorMessage = "The postal code is too long (20 characters at most).")]
    public string? PostalCode { get; set; }

    [Required(ErrorMessage = "Choose your country.")]
    [StringLength(2, MinimumLength = 2, ErrorMessage = "Choose your country.")]
    public string? CountryCode { get; set; }

    // Not required here: an address for which the store lists no delivery option must be submittable (the controller asks for an
    // option once the address is saved and options are listed).
    [StringLength(StoreIds.MaxLength, ErrorMessage = "Choose a delivery option.")]
    public string? ShippingOptionId { get; set; }

    [Required(ErrorMessage = "Choose a payment method.")]
    [StringLength(StoreIds.MaxLength, ErrorMessage = "Choose a payment method.")]
    public string? PaymentProviderId { get; set; }

    /// <summary>The order total the visitor saw (invariant decimal text), posted back and compared before the order is placed.</summary>
    [StringLength(32)]
    public string? ExpectedTotal { get; set; }

    /// <summary>The delivery option that was included in <see cref="ExpectedTotal"/>.</summary>
    [StringLength(StoreIds.MaxLength)]
    public string? ExpectedOptionId { get; set; }
}

public class CheckoutPageViewModel
{
    public required StoreCart Cart { get; init; }

    public required CheckoutForm Form { get; init; }

    public IReadOnlyList<StoreCountry> Countries { get; init; } = [];

    public IReadOnlyList<StoreShippingOption> Options { get; init; } = [];

    public IReadOnlyList<StorePaymentProvider> Providers { get; init; } = [];

    /// <summary>The first error of each field, by property name.</summary>
    public IReadOnlyDictionary<string, string> Errors { get; init; } = new Dictionary<string, string>();

    /// <summary>A general message for a failed step (never store text).</summary>
    public string? FormError { get; init; }

    /// <summary>The tax-exclusive delivery price included in <see cref="DisplayTotal"/>, or null without a selected option.</summary>
    public decimal? DisplayShipping { get; init; }

    /// <summary>The tax row of the summary (all tax of <see cref="DisplayTotal"/>).</summary>
    public decimal DisplayTax { get; init; }

    /// <summary>The discount row: what makes the rows add up to <see cref="DisplayTotal"/>.</summary>
    public decimal DisplayDiscount { get; init; }

    /// <summary>The total including the selected delivery option.</summary>
    public decimal DisplayTotal { get; init; }
}
