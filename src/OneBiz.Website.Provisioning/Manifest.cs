using OrchardCore.Modules.Manifest;

[assembly: Module(
    Id = "OneBiz.Website.Provisioning",
    Name = "OneBiz Website Provisioning",
    Author = "OneBiz",
    Version = "1.0.0",
    Description = "Desired-state provisioning API for OneBiz tenant websites.",
    Category = "OneBiz",
    DefaultTenantOnly = true,
    IsAlwaysEnabled = true
)]
