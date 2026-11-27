var builder = DistributedApplication.CreateBuilder(args);

// Infrastructure
var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .WithPgAdmin();
var platformDb = postgres.AddDatabase("platformdb");

var redis = builder.AddRedis("redis");

var rabbitmq = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin();

// The realm JSON is the source of truth for identity config, so Keycloak has no data volume:
// every start re-imports infra/keycloak/onebiz-realm.json.
var keycloak = builder.AddKeycloak("keycloak", port: 8080)
    .WithRealmImport("../../infra/keycloak");

var mailpit = builder.AddMailPit("mailpit");

// Services
var platform = builder.AddDotnetProject("platform", "../OneBiz.Platform/OneBiz.Platform.csproj")
    .WithReference(platformDb).WaitFor(platformDb)
    .WithReference(redis).WaitFor(redis)
    .WithReference(rabbitmq).WaitFor(rabbitmq)
    .WithReference(keycloak).WaitFor(keycloak)
    .WithReference(mailpit);

builder.AddDotnetProject("gateway", "../OneBiz.Gateway/OneBiz.Gateway.csproj")
    .WithExternalHttpEndpoints()
    .WithReference(platform).WaitFor(platform)
    .WithReference(redis).WaitFor(redis)
    .WithReference(keycloak).WaitFor(keycloak);

builder.Build().Run();
