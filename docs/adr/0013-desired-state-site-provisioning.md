# ADR-013: Desired-state site provisioning

- **Status:** accepted
- **Date:** 2026-11-29

## Context

[ADR-012](0012-tenant-websites-on-orchard-core.md) hosts all tenant websites on a single Orchard Core process
(`src/OneBiz.Website`) backed by one PostgreSQL database (`website`) using the **Bridge** isolation model: one Orchard
shell and table prefix per platform tenant, served on a separate sites origin through `OneBiz.Gateway`, with the
host-only `Default` tenant on prefix `host` blocked from browsers.

Whether a tenant has a live website is owned by the control plane (`OneBiz.Platform`): plans including the `website`
module (Growth and up) get a running site, Free tenants have none, and downgrading off `website` must take the site
offline without deleting its content. Control-plane changes are published via the transactional outbox and RabbitMQ
([ADR-005](0005-integration-events-with-a-transactional-outbox.md)), including `tenant.created` from signup
([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md)) and `subscription.changed` from plan changes, while
reads of subscriptions and commerce stores run under PostgreSQL row-level security
([ADR-003](0003-row-level-security-and-app-role.md)).

Automating tenant website lifecycle across the control plane and Orchard Core raises four design questions:

- How to keep the website host decoupled from the plan catalog and message broker while applying site state, site name,
  and commerce settings idempotently in one call.
- How to handle duplicate, reordered, concurrent, or missed events — plus seeded tenants that never emitted
  `tenant.created` — without letting an older reconciliation overwrite newer state.
- How to create, set up, disable, and re-enable Orchard Core shells in a shared host without exposing Orchard's setup
  wizard or unvetted features.
- How to authenticate control-plane calls to `OneBiz.Website` without risking token replay against the Keycloak Admin
  REST API.

## Decision

The control plane (`OneBiz.Platform`) owns *whether* a tenant has a site and reconciles full desired state into
`OneBiz.Website` via a Kubernetes-controller-style level-triggered loop calling an authenticated, idempotent `PUT` API
hosted by the `OneBiz.Website.Provisioning` module on the `Default` tenant.

**Control-plane ownership and desired-state API**

- `OneBiz.Platform` decides site entitlement and metadata; `OneBiz.Website` never evaluates plans or consumes bus
  events and only converges each tenant shell to the desired state pushed to it.
- `SiteProvisioningEndpoints` (`src/OneBiz.Website.Provisioning/SiteProvisioningEndpoints.cs`) exposes
  `PUT /host/api/onebiz/sites/{slug}` accepting `SiteDesiredStateRequest`
  (`src/OneBiz.Website.Provisioning/SiteContracts.cs`: `{name, enabled, commerce: {store_url, publishable_key} | null}`)
  and returning `SiteProvisioningResponse` (`{slug, name, state, created}`), plus `GET /host/api/onebiz/sites/{slug}`
  returning `SiteStatusResponse` (`404` when absent; disabled/uninitialized shells return the last recorded site name
  and `commerce: null`). `SiteValidation.ValidatePut` (`src/OneBiz.Website.Provisioning/SiteValidation.cs`) validates
  slugs against `ReservedTenantSlugs` (`src/OneBiz.Contracts/ReservedTenantSlugs.cs`), trimmed `name` (1–100 chars),
  required `enabled`, and optional `commerce` (`http`/`https` absolute `store_url`, 1–200 char `publishable_key`).
- `PUT` is idempotent: repeating the same desired state makes no changes and returns `created: false`. Three states
  are modeled: `absent` (`enabled: false` with no existing shell creates nothing and returns `state: "absent"`),
  `running` (`enabled: true` creates/sets up or re-enables the shell and updates site settings), and `disabled`
  (downgrade below Growth transitions the Orchard shell to `Disabled`, preserving `OneBizSiteName`, tables, and content
  so a later upgrade re-enables it intact).

**Level-triggered reconciliation, serialization, and startup resync**

- Reconciliation is **level-triggered**, not edge-triggered: `SiteProvisioningHandlers`
  (`src/OneBiz.Platform/Websites/SiteProvisioningHandlers.cs`) treats `TenantCreated`
  (`src/OneBiz.Contracts/TenantCreated.cs`) and `SubscriptionChanged`
  (`src/OneBiz.Contracts/SubscriptionChanged.cs`) as triggers only, ignoring their payloads and calling
  `ISiteReconciler.ReconcileAsync(message.TenantId, cancellationToken)`.
- `SiteReconciler` (`src/OneBiz.Platform/Websites/SiteReconciler.cs`) reads current state via `SiteStateReader`
  (`src/OneBiz.Platform/Websites/SiteStateReader.cs`), which creates a fresh DI scope, binds `TenantContext` before
  opening `PlatformDbContext` so `TenantConnectionInterceptor` enforces PostgreSQL RLS
  ([ADR-003](0003-row-level-security-and-app-role.md)) alongside EF Core query filters, and loads the tenant, active
  plan modules (`Modules.Website`), and optional `CommerceStore` (`Url`, `PublishableKey`) into `SiteDesiredState`
  before calling `IWebsiteSites.PutAsync`. Duplicate and reordered events are therefore harmless.
- `SiteReconciliationLock` (`src/OneBiz.Platform/Websites/SiteReconciliationLock.cs`) serializes per-tenant
  reconciliation from the database read through the outbound HTTP `PUT` with a PostgreSQL session-level advisory lock
  (`pg_advisory_lock` / `pg_advisory_unlock` on a dedicated `platformdb` `NpgsqlConnection`, keyed by
  `hashtextextended("website-reconcile:{tenantId}", 1)`, seed `1`, disjoint from `Billing.PlanChangeLock` and
  `Commerce.CommerceProjection`). A session lock avoids holding a database transaction open across HTTP calls while
  preventing a slow reconciliation from overwriting a newer one; unlock failures clear the pool so PostgreSQL drops the
  session lock.
- `SiteResyncService` (`src/OneBiz.Platform/Websites/SiteResyncService.cs`), controlled by
  `Website:Provisioner:ResyncOnStartup` (default `true` in `WebsiteProvisionerOptions`,
  `src/OneBiz.Platform/Websites/WebsiteProvisionerOptions.cs`), waits for `ApplicationStarted` and reconciles all
  tenants ordered by `CreatedAt` once on startup (continuing past per-tenant failures and retrying outer failures after
  `5 s`, `15 s`, `60 s` without crashing the host). Seeded tenants such as `bakery-b` (on Growth in
  `src/OneBiz.Platform.Data/DevDataSeeder.cs`) get their site this way, and missed events heal on the next start.

**Messaging, retries, and HTTP resilience**

- `PlatformMessaging` (`src/OneBiz.Platform/Messaging/PlatformMessaging.cs`) declares durable queue `platform.websites`
  (`EventTypes.PlatformWebsitesQueue` in `src/OneBiz.Contracts/SubscriptionChanged.cs`) bound to `tenant.*` and
  `subscription.*` on durable topic exchange `onebiz.events` ([ADR-005](0005-integration-events-with-a-transactional-outbox.md)),
  and consumes it with `.ProcessInline()` so RabbitMQ acknowledges only after the `PUT` succeeds.
- `SiteProvisioningHandlers.Configure(HandlerChain)` applies a handler-scoped error policy: 4xx
  `WebsiteProvisioningException` moves immediately to the error queue; transient failures (null/5xx
  `WebsiteProvisioningException`, `HttpRequestException`, `TimeoutException`, `TimeoutRejectedException`,
  `BrokenCircuitException`, and `TaskCanceledException` wrapping `TimeoutException`) retry with cooldowns of `2 s`,
  `10 s`, and `30 s`, then move to the error queue.
- Publishing `TenantCreated` and `SubscriptionChanged` keeps explicit RabbitMQ routing (`ToRabbitRoutingKey` +
  `UseDurableOutbox()`), suppressing Wolverine local auto-routing so events go only to RabbitMQ and never run
  `SiteProvisioningHandlers` in-process — proven by
  `WebsiteProvisioningTests.PublishingSubscriptionChangedAndTenantCreatedRoutesOnlyToRabbitMqNotLocally`
  (`tests/OneBiz.Platform.Tests/WebsiteProvisioningTests.cs`).
- Because `PUT /host/api/onebiz/sites/{slug}` is idempotent, `WebsiteProvisioningServices.AddWebsiteProvisioning`
  (`src/OneBiz.Platform/Websites/WebsiteProvisioningServices.cs`) keeps `OneBiz.ServiceDefaults`'s standard HTTP
  resilience retries on `WebsiteSitesClient` — in contrast with signup's `POST` to Keycloak
  ([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md)), where `ProvisioningServices` disables retries on
  `HttpMethod.Post`.

**Orchard Core provisioning module, recipe, and routing guard**

- Website-side provisioning lives in module `OneBiz.Website.Provisioning`
  (`src/OneBiz.Website.Provisioning/Manifest.cs`), marked `DefaultTenantOnly = true` and `IsAlwaysEnabled = true`, and
  listed in `OrchardCore:Default:Features` (`src/OneBiz.Website/appsettings.json`) so an already set-up host enables it.
- `SiteProvisioningService` (`src/OneBiz.Website.Provisioning/SiteProvisioningService.cs`) guards each slug with
  Orchard's `IDistributedLock` (`"onebiz-site:" + slug`, 30 s timeout, 5 min expiration; returns `503` with
  `Retry-After: 5` when busy). Shell names map via `SiteValidation.ShellNameForSlug` (`slug.Replace('-', '_')`, since
  Orchard's `TenantValidator` / `TenantSetupOptions` allow only `^\w+$` and slugs never contain underscores);
  `RequestUrlPrefix` is `slug`; database settings copy `Default` (Bridge, [ADR-012](0012-tenant-websites-on-orchard-core.md));
  each shell stores a random table prefix `t_` + 10 lowercase hex chars (`GenerateTablePrefix`, short for PostgreSQL's
  63-byte identifier limit) and a random 32-byte hex `Secret`. Retrying an `Uninitialized` shell allocates a fresh
  prefix first (logging the abandoned prefix at warning level), and a prefix-collision setup error retries once with a
  new prefix.
- Setup runs `ISetupService.SetupAsync` (under an isolated `DefaultHttpContext`) with recipe `OneBizStorefront`
  (`src/OneBiz.Website.Provisioning/Recipes/OneBizStorefront.recipe.json`), which sets `TheAdmin`/`TheTheme`, defines
  the `Page` content type with a seeded `Welcome` home page, and enables only vetted features: `OrchardCore.Admin`,
  `OrchardCore.Settings`, `OrchardCore.Themes`, `OrchardCore.Contents`, `OrchardCore.ContentTypes`,
  `OrchardCore.Title`, `OrchardCore.Autoroute`, `OrchardCore.Html`, `OrchardCore.Flows`, `OrchardCore.Widgets`,
  `OrchardCore.Liquid`, `OrchardCore.Users`, `OrchardCore.Roles`, `OrchardCore.HomeRoute`, `OrchardCore.Navigation`,
  `OrchardCore.Menu`, `OrchardCore.Resources`, `TheTheme`, and `TheAdmin`. High-risk or host-only features stay off:
  `OrchardCore.Tenants`, `OrchardCore.Workflows`, `OrchardCore.Scripting.JavaScript`, `OrchardCore.Deployment`,
  `OrchardCore.Deployment.Remote`, `OrchardCore.OpenId.Server`, `OrchardCore.Apis.GraphQL`, `OrchardCore.Queries`,
  `OrchardCore.Queries.Sql`, and `OneBiz.Website.Provisioning`.
- `SiteName` and `OneBizCommerceSettings` (`src/OneBiz.Website.Provisioning/OneBizCommerceSettings.cs`, storing Medusa
  `StoreUrl` and `PublishableKey` for the storefront module in a later step) are written to the tenant's `ISiteService`
  settings. Each site gets local admin `site-admin` (`site-admin@{slug}.sites.onebiz.test`) with a random 32-character
  password (`GenerateAdminPassword`) that is never stored or logged — a placeholder until SSO in the next step.
- In `src/OneBiz.Website/Program.cs`, the middleware before `app.UseOrchardCore()` checks
  `IRunningShellTable.Match(..., fallbackToDefault: false)` and returns `404` when no shell matches or a matched
  non-`Default` shell is not `Running` (uninitialized, failed setup, initializing, or disabled) — never Orchard's
  interactive setup wizard.

**Service-to-service authentication and network boundary**

- `OneBiz.Website.Provisioning.Startup` (`src/OneBiz.Website.Provisioning/Startup.cs`) registers JWT bearer scheme and
  policy `OneBizProvisioning` (leaving Orchard's cookie scheme intact) from `OneBiz:Provisioning` (`Authority`,
  `Audience` default `onebiz-website`, `ClientId` default `onebiz-site-provisioner`, `MapInboundClaims = false`),
  requiring audience `onebiz-website` and `azp` equal to `onebiz-site-provisioner`. Missing `Authority` fails closed
  (`MissingAuthorityWarning`, `context.Fail(...)`, and policy check).
- `infra/keycloak/onebiz-realm.json` defines a **separate** confidential client `onebiz-site-provisioner`
  (`serviceAccountsEnabled: true`, no browser flows, `defaultClientScopes: ["basic"]`, protocol mapper
  `website-audience` adding audience `onebiz-website`) whose service account `service-account-onebiz-site-provisioner`
  has no roles. Unlike `onebiz-provisioner` ([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md), which holds
  `manage-realm`, `manage-users`, and `kc-admin-api`), tokens sent to `OneBiz.Website` cannot be replayed against the
  Keycloak Admin REST API.
- `WebsiteSitesClient` (`src/OneBiz.Platform/Websites/WebsiteSitesClient.cs`) obtains tokens with
  `Website:Provisioner:ClientId`/`ClientSecret` from `Keycloak:Provisioner:AdminUrl`/`Realm`, caches them in a
  dedicated keyed `KeycloakTokenCache` (`WebsiteProvisioningServices.TokenCacheKey = "website-provisioner"`), and
  invalidates and retries once on `401`. The API lives on the `Default` tenant (`/host`), which `OneBiz.Gateway` never
  forwards ([ADR-012](0012-tenant-websites-on-orchard-core.md)); in `src/OneBiz.AppHost/AppHost.cs`, `platform`
  references and waits for `website` directly (`Website:Provisioner:BaseUrl` default `https+http://website`), sharing
  persisted secret `site-provisioner-client-secret` with Keycloak (`ONEBIZ_SITE_PROVISIONER_CLIENT_SECRET`), while
  `website` receives `OneBiz__Provisioning__Authority`.

## Consequences

- **Self-healing, order-independent provisioning (positive).** Level-triggered reconciliation from PostgreSQL,
  idempotent `PUT`, per-tenant advisory locking, and startup resync handle duplicates, reordering, concurrent changes,
  and seeded tenants (`bakery-b`) without overwriting newer state.
- **Clean control-plane boundary and RLS compliance (positive).** `OneBiz.Website` stays decoupled from RabbitMQ and
  the plan catalog, while `SiteStateReader` enforces PostgreSQL RLS ([ADR-003](0003-row-level-security-and-app-role.md)).
- **Least-privilege auth and hardened tenant surface (positive).** Dedicated `onebiz-site-provisioner` prevents replay
  against Keycloak's Admin API; fail-closed authority checks, `/host` confinement, vetted recipe features, and `404` on
  non-`Running` shells keep the setup wizard unreachable.
- **Non-destructive downgrades (positive).** Downgrading below Growth disables the shell while keeping tables and
  content so a later upgrade restores the site.
- **Extra credential, queue, and startup dependency (negative).** Adds another Keycloak client secret
  (`site-provisioner-client-secret`), another durable queue (`platform.websites`), and `platform` waiting for `website`
  in `AppHost.cs`.
- **No site removal (accepted risk).** Tenant deletion does not exist in the platform yet, so shells are only disabled.
- **Abandoned tables from failed setups (accepted risk).** Partial tables from a failed setup stay in the `website`
  database after a retry allocates a fresh prefix (logged with the old prefix) and need manual cleanup.
- **Single-replica website lock assumption (accepted risk).** The per-slug `IDistributedLock` on `OneBiz.Website` uses
  Orchard's local lock and startup resync assumes one website replica; scale-out needs a shared lock
  (`OrchardCore.Redis.Lock`, [ADR-012](0012-tenant-websites-on-orchard-core.md)).
- **O(tenants) sequential startup resync (accepted risk).** `SiteResyncService` issues one sequential `PUT` per tenant
  on boot; at scale it must become a periodic, paged resync.
- **Eventual consistency after plan changes (accepted risk).** After an upgrade the site appears asynchronously within
  seconds (end-to-end checks poll up to 90 s).
- **Unusable local `site-admin` password until SSO (accepted risk).** The random `site-admin` password is never stored,
  so nobody can log into a tenant site's admin until SSO lands in the next step.

## Alternatives considered

- **Orchard Core's built-in Tenants API (`/api/tenants/create|setup|enable|disable`).** OpenId-protected (requiring
  `OrchardCore.OpenId.Server` on the host) and multi-step imperative, without applying `SiteName` /
  `OneBizCommerceSettings` or desired-state semantics in one call. Rejected.
- **Edge-triggered event handlers acting on event payloads.** Creating or disabling sites directly from event fields
  breaks under reordering and lost events and misses seeded tenants. Rejected.
- **Provisioning from the website side by consuming RabbitMQ in Orchard Core.** Couples the CMS host to the message
  broker, plan catalog, and commerce store registry. Rejected.
- **Shared secret instead of JWT bearer tokens.** Simpler wiring, but no issuer, standard audience/client validation,
  or token rotation. Rejected.
- **Reusing `onebiz-provisioner`.** Avoids a second client, but its `manage-realm` / `manage-users` / `kc-admin-api`
  tokens could be replayed against the Keycloak Admin REST API if leaked to the website host. Rejected.
- **Deterministic table prefix from a slug hash.** Avoids storing prefixes, but risks collisions and breaks retried
  setups when partial tables from a failed attempt already exist. Rejected.
