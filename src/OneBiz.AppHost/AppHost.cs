using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

const string Realm = "onebiz";

// Every tenant website has its own browser origin https://{slug}.{SitesDomain}:{SitesPort}/ (own cookies, own scripts' origin).
// *.localhost resolves to loopback and the .NET dev certificate has the SAN *.dev.localhost, so no hosts file or extra certificate is needed.
const string SitesDomain = "dev.localhost";
const int SitesPort = 7010;
var sitesOriginTemplate = "https://{slug}." + SitesDomain + ":" + SitesPort;

// Infrastructure
var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .WithPgAdmin();
var platformDb = postgres.AddDatabase("platformdb");
var websiteDb = postgres.AddDatabase("websitedb", databaseName: "website");

// The platform API connects as onebiz_app: not the table owner, not a superuser, so PostgreSQL row-level
// security applies to it. The migration service connects as the owner and gives the role this password.
var platformDbAppPassword = builder.AddParameter(
    "platformdb-app-password",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);
var platformDbAppConnection = ReferenceExpression.Create(
    $"Host={postgres.Resource.Host};Port={postgres.Resource.Port};Database=platformdb;Username=onebiz_app;Password={platformDbAppPassword}");

var redis = builder.AddRedis("redis");

var rabbitmq = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin();

// Generated once and stored in the AppHost user secrets, shared by Keycloak (realm import) and the gateway.
var gatewayClientSecret = builder.AddParameter(
    "gateway-client-secret",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

// Shared by Keycloak (realm import) and the platform, which uses it to create organizations on signup.
var provisionerClientSecret = builder.AddParameter(
    "provisioner-client-secret",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

// Shared by Keycloak (realm import) and the platform, which uses it to reconcile tenant websites.
var siteProvisionerClientSecret = builder.AddParameter(
    "site-provisioner-client-secret",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

// Shared by Keycloak (realm import) and the website host for tenant admin single sign-on.
var sitesClientSecret = builder.AddParameter(
    "sites-client-secret",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

// The realm JSON is the source of truth for identity config, so Keycloak has no data volume:
// every start re-imports infra/keycloak/onebiz-realm.json.
var keycloak = builder.AddKeycloak("keycloak", port: 8080)
    .WithRealmImport("../../infra/keycloak");
// Aspire 17 names this endpoint "http", but with the dev certificate it serves HTTPS (container port 8443).
var keycloakUrl = keycloak.GetEndpoint("http");

var mailpit = builder.AddMailPit("mailpit");

// Commerce: one Medusa container and one database per tenant (silo model), all built from apps/medusa.
// JWT, cookie and admin secrets are generated per store. The service name doubles as the store URL the platform records (http://medusa-<tenant>, resolved by
// service discovery), so only the gateway and the migration service need references to the stores.
// The admin SPA bakes the public API URL at build time. It is the gateway's https port from its "https" launch profile
// (src/OneBiz.Gateway/Properties/launchSettings.json), which is also the origin the browser uses.
const string MedusaBackendUrl = "https://localhost:7008/apps/commerce";
// The store and the site that show a complete demo shop: product catalog with photos (served by the site theme) and landing page.
// One table drives both sides: the Medusa variables of the store and the Orchard mapping slug -> demo content name
// (OneBiz:DemoShop:Sites). The names are the ones of DemoShopNames (OneBiz.Website.Provisioning) and of apps/medusa/src/scripts/demo-shops.
(string Tenant, string Name, string? DemoShop)[] storeTenants =
[
    ("bakery-a", "Bakery A", "golden-crust"),
    ("bakery-b", "Bakery B", "plum-praline"),
];
var stores = storeTenants.Select(t =>
{
    var service = $"medusa-{t.Tenant}";
    var database = postgres.AddDatabase($"{service}-db", databaseName: $"medusa_{t.Tenant.Replace('-', '_')}");
    // Per-store signing secrets: a token issued by one tenant's store must not verify on another's.
    var jwtSecret = Secret($"{service}-jwt-secret");
    var cookieSecret = Secret($"{service}-cookie-secret");
    var adminPassword = Secret($"{service}-admin-password");
    // Shared only by this store and the gateway: lets the gateway mint admin tokens for this tenant's store.
    var ssoSecret = Secret($"{service}-sso-secret");
    var adminEmail = $"admin@{t.Tenant}.onebiz.test";
    var store = builder.AddDockerfile(service, "../../apps/medusa")
        .WithHttpEndpoint(targetPort: 9000, name: "http")
        .WithHttpHealthCheck("/health")
        .WithEnvironment("DATABASE_URL", database.Resource.UriExpression)
        .WithEnvironment("JWT_SECRET", jwtSecret)
        .WithEnvironment("COOKIE_SECRET", cookieSecret)
        .WithEnvironment("ONEBIZ_TENANT_NAME", t.Name)
        .WithEnvironment("ONEBIZ_TENANT_SLUG", t.Tenant)
        .WithEnvironment("RABBITMQ_URL", rabbitmq.Resource.UriExpression)
        .WithEnvironment("MEDUSA_ADMIN_EMAIL", adminEmail)
        .WithEnvironment("MEDUSA_ADMIN_PASSWORD", adminPassword)
        .WithEnvironment("ONEBIZ_SSO_SECRET", ssoSecret)
        .WithBuildArg("MEDUSA_BACKEND_URL", MedusaBackendUrl)
        // Traces go to the dashboard over its HTTPS OTLP endpoint. The container trusts the dashboard's developer certificate
        // through Aspire's certificate trust; Node reads the extra authority from NODE_EXTRA_CA_CERTS.
        .WithOtlpExporter()
        .WithDeveloperCertificateTrust(true)
        .WithCertificateTrustConfiguration(ctx =>
        {
            ctx.EnvironmentVariables["NODE_EXTRA_CA_CERTS"] = ctx.CertificateBundlePath;
            return Task.CompletedTask;
        })
        // Uploaded product images (the store's local file provider) survive recreating the container.
        .WithVolume($"{service}-static", "/app/.medusa/server/static")
        .WaitFor(database)
        .WaitFor(rabbitmq);
    if (t.DemoShop is not null)
    {
        store.WithEnvironment(
            "ONEBIZ_DEMO_ASSETS_URL",
            sitesOriginTemplate.Replace("{slug}", t.Tenant, StringComparison.Ordinal) + "/OneBiz.Website.ShopTheme/demo");
        store.WithEnvironment("ONEBIZ_DEMO_SHOP", t.DemoShop);
    }

    return (t.Tenant, Service: service, Store: store, AdminEmail: adminEmail, AdminPassword: adminPassword, SsoSecret: ssoSecret);
}).ToArray();

// Services
// Applies EF Core migrations and exits; the platform starts only after it completed successfully.
var migrations = builder.AddDotnetProject("migrations", "../OneBiz.MigrationService/OneBiz.MigrationService.csproj")
    .WithReference(platformDb).WaitFor(platformDb)
    .WithEnvironment("PlatformDb__AppRolePassword", platformDbAppPassword);
// The migration service registers every store in the control plane once the store has seeded itself.
foreach (var s in stores)
{
    migrations
        .WithReference(s.Store.GetEndpoint("http")).WaitFor(s.Store)
        .WithEnvironment($"Commerce__Stores__{s.Tenant}__Url", $"http://{s.Service}")
        .WithEnvironment($"Commerce__Stores__{s.Tenant}__AdminEmail", s.AdminEmail)
        .WithEnvironment($"Commerce__Stores__{s.Tenant}__AdminPassword", s.AdminPassword);
}

var platform = builder.AddDotnetProject("platform", "../OneBiz.Platform/OneBiz.Platform.csproj",
        options => options.LaunchProfileName = "https")
    .WithEnvironment("ConnectionStrings__platformdb", platformDbAppConnection).WaitForCompletion(migrations)
    .WithReference(redis).WaitFor(redis)
    .WithReference(rabbitmq).WaitFor(rabbitmq)
    .WithReference(keycloak).WaitFor(keycloak)
    .WithReference(mailpit)
    .WithEnvironment("Jwt__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/{Realm}"))
    .WithEnvironment("Keycloak__Provisioner__AdminUrl", keycloakUrl)
    .WithEnvironment("Keycloak__Provisioner__Realm", Realm)
    .WithEnvironment("Keycloak__Provisioner__ClientSecret", provisionerClientSecret)
    // The platform registers https://{slug}.dev.localhost:7010/signin-oidc on the Keycloak client of the sites for every running site.
    .WithEnvironment("Website__SitesOrigin", sitesOriginTemplate);

// Website: one Orchard Core host, one Orchard tenant per platform tenant (Bridge model).
// The Default tenant is host-only (prefix "host") and stays internal; each site is a tenant bound to its own host
// ({slug}.dev.localhost) and is served by the gateway's sites listener (port 7010) selected by the Host header.
// Dedicated password generator so Orchard Core's default ASP.NET Identity password policy stays intact for all tenants.
var websiteAdminPassword = builder.AddParameter(
    "website-admin-password",
    new GenerateParameterDefault
    {
        MinLength = 32,
        Special = true,
        MinLower = 1,
        MinUpper = 1,
        MinNumeric = 1,
        MinSpecial = 1,
    },
    secret: true,
    persist: true);
var website = builder.AddDotnetProject("website", "../OneBiz.Website/OneBiz.Website.csproj",
        options => options.LaunchProfileName = "https")
    .WithHttpHealthCheck("/health")
    .WithReference(websiteDb).WaitFor(websiteDb)
    .WithEnvironment("OrchardCore__DatabaseProvider", "Postgres")
    .WithEnvironment("OrchardCore__Default__RequestUrlPrefix", "host")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__AutoSetupPath", "")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__ShellName", "Default")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__SiteName", "OneBiz Website Host")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__SiteTimeZone", "UTC")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__AdminUsername", "host-admin")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__AdminEmail", "host-admin@onebiz.test")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__AdminPassword", websiteAdminPassword)
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__DatabaseProvider", "Postgres")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__DatabaseTablePrefix", "oc_host")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__RecipeName", "SaaS")
    .WithEnvironment("OrchardCore__OrchardCore_AutoSetup__Tenants__0__RequestUrlPrefix", "host")
    .WithEnvironment("OneBiz__Sites__Domain", SitesDomain)
    .WithEnvironment("OneBiz__Provisioning__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/{Realm}"))
    .WithEnvironment("OneBiz__SiteSso__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/{Realm}"))
    .WithEnvironment("OneBiz__SiteSso__ClientId", "onebiz-sites")
    .WithEnvironment("OneBiz__SiteSso__ClientSecret", sitesClientSecret);

// Product grids and product pages read each tenant's own store server-side; the site is given the store's http endpoint so the
// recorded URL (http://medusa-<tenant>) resolves through service discovery. No WaitFor: a store that is still starting only
// shows the "temporarily unavailable" text.
foreach (var s in stores)
{
    website.WithReference(s.Store.GetEndpoint("http"));
}

// The sites that get a demo shop, with the name of their content (OneBiz:DemoShop:Sites:<slug>).
foreach (var t in storeTenants.Where(t => t.DemoShop is not null))
{
    website.WithEnvironment($"OneBiz__DemoShop__Sites__{t.Tenant}", t.DemoShop!);
}

platform
    .WithReference(website).WaitFor(website)
    .WithEnvironment("Website__Provisioner__ClientSecret", siteProvisionerClientSecret);

var gateway = builder.AddDotnetProject("gateway", "../OneBiz.Gateway/OneBiz.Gateway.csproj",
        options => options.LaunchProfileName = "https")
    // Separate origin for tenant-controlled Orchard HTML so tenant scripts are not same-origin with BFF /api/** or /bff/**.
    // Declared before WithExternalHttpEndpoints() so Aspire marks "sites" external alongside the launch-profile endpoints.
    .WithHttpsEndpoint(port: SitesPort, name: "sites")
    .WithExternalHttpEndpoints()
    .WithReference(platform).WaitFor(platform)
    .WithReference(website)
    .WithReference(redis).WaitFor(redis)
    .WithReference(rabbitmq).WaitFor(rabbitmq)
    .WithReference(keycloak).WaitFor(keycloak)
    .WithEnvironment("Oidc__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/{Realm}"))
    .WithEnvironment("Oidc__ClientSecret", gatewayClientSecret);
gateway.WithEnvironment("Website__PublicOrigin", gateway.GetEndpoint("sites", KnownNetworkIdentifiers.LocalhostNetwork));
gateway.WithEnvironment("Website__SitesDomain", SitesDomain);
// Aspire proxies the public port 7010 to a generated Kestrel port, so the gateway selects the sites pipeline by the
// endpoint's target port (the port its listener actually binds), not by the public one.
gateway.WithEnvironment("Website__ListenerPort",
    gateway.GetEndpoint("sites").Property(EndpointProperty.TargetPort));
foreach (var s in stores)
{
    gateway.WithReference(s.Store.GetEndpoint("http"))
        .WithEnvironment($"Commerce__Sso__Stores__{s.Tenant}__Secret", s.SsoSecret);
}

// React shell (web/shell). The gateway serves the shell's production build on the app origin (https://localhost:7008), under the
// same CSP as in production, so there is no Vite dev server and no port of its own: the resource runs "vite build --watch" and
// rewrites web/shell/dist on every change. Reload the page after a rebuild.
// Run mode only: in publish mode the default JavaScript image would build the bundle but serve nothing. Packaging the bundle into
// the gateway image is a later step.
if (builder.ExecutionContext.IsRunMode)
{
    var shell = builder.AddJavaScriptApp("shell", "../../web/shell", "watch")
        .WithNpm(install: true);
    gateway
        .WithEnvironment("Shell__Root", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../web/shell/dist")))
        .WaitFor(shell);
}

// Placeholders in the realm JSON (${ONEBIZ_...}) are resolved by Keycloak at import time.
// Two gateway URLs: the browser one (localhost) for redirects, and the container-network one
// that Keycloak itself calls for back-channel logout. The latter is plain HTTP inside the dev network;
// the logout token is signed, so integrity does not depend on TLS here.
keycloak
    .WithEnvironment("ONEBIZ_GATEWAY_CLIENT_SECRET", gatewayClientSecret)
    .WithEnvironment("ONEBIZ_PROVISIONER_CLIENT_SECRET", provisionerClientSecret)
    .WithEnvironment("ONEBIZ_SITE_PROVISIONER_CLIENT_SECRET", siteProvisionerClientSecret)
    .WithEnvironment("ONEBIZ_SITES_CLIENT_SECRET", sitesClientSecret)
    .WithEnvironment("ONEBIZ_GATEWAY_URL", gateway.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork))
    .WithEnvironment("ONEBIZ_GATEWAY_BACKCHANNEL_URL", gateway.GetEndpoint("http"));

builder.Build().Run();

IResourceBuilder<ParameterResource> Secret(string name) => builder.AddParameter(
    name, new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true);
