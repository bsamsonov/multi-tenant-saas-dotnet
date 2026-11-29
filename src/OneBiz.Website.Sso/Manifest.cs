using OrchardCore.Modules.Manifest;

[assembly: Module(
    Id = "OneBiz.Website.Sso",
    Name = "OneBiz Website Single Sign-On",
    Author = "OneBiz",
    Version = "1.0.0",
    Description = "Keycloak single sign-on into the admin of a OneBiz tenant website.",
    Category = "OneBiz",
    Dependencies = ["OrchardCore.Users.ExternalAuthentication"]
)]
