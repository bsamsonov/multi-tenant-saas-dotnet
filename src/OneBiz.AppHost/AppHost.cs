using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

const string Realm = "onebiz";

// Infrastructure
var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .WithPgAdmin();
var platformDb = postgres.AddDatabase("platformdb");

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

// The realm JSON is the source of truth for identity config, so Keycloak has no data volume:
// every start re-imports infra/keycloak/onebiz-realm.json.
var keycloak = builder.AddKeycloak("keycloak", port: 8080)
    .WithRealmImport("../../infra/keycloak");
// Aspire 17 names this endpoint "http", but with the dev certificate it serves HTTPS (container port 8443).
var keycloakUrl = keycloak.GetEndpoint("http");

var mailpit = builder.AddMailPit("mailpit");

// Services
// Applies EF Core migrations and exits; the platform starts only after it completed successfully.
var migrations = builder.AddDotnetProject("migrations", "../OneBiz.MigrationService/OneBiz.MigrationService.csproj")
    .WithReference(platformDb).WaitFor(platformDb)
    .WithEnvironment("PlatformDb__AppRolePassword", platformDbAppPassword);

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
    .WithEnvironment("Keycloak__Provisioner__ClientSecret", provisionerClientSecret);

var gateway = builder.AddDotnetProject("gateway", "../OneBiz.Gateway/OneBiz.Gateway.csproj",
        options => options.LaunchProfileName = "https")
    .WithExternalHttpEndpoints()
    .WithReference(platform).WaitFor(platform)
    .WithReference(redis).WaitFor(redis)
    .WithReference(rabbitmq).WaitFor(rabbitmq)
    .WithReference(keycloak).WaitFor(keycloak)
    .WithEnvironment("Oidc__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/{Realm}"))
    .WithEnvironment("Oidc__ClientSecret", gatewayClientSecret);

// Placeholders in the realm JSON (${ONEBIZ_...}) are resolved by Keycloak at import time.
// Two gateway URLs: the browser one (localhost) for redirects, and the container-network one
// that Keycloak itself calls for back-channel logout. The latter is plain HTTP inside the dev network;
// the logout token is signed, so integrity does not depend on TLS here.
keycloak
    .WithEnvironment("ONEBIZ_GATEWAY_CLIENT_SECRET", gatewayClientSecret)
    .WithEnvironment("ONEBIZ_PROVISIONER_CLIENT_SECRET", provisionerClientSecret)
    .WithEnvironment("ONEBIZ_GATEWAY_URL", gateway.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork))
    .WithEnvironment("ONEBIZ_GATEWAY_BACKCHANNEL_URL", gateway.GetEndpoint("http"));

builder.Build().Run();
