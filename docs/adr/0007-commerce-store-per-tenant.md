# ADR-007: Commerce store per tenant

- **Status:** accepted
- **Date:** 2026-11-28

## Context

[ADR-002](0002-tenant-isolation-models.md) assigns commerce to the Silo isolation model, in contrast to the pooled
control plane protected by row-level security ([ADR-003](0003-row-level-security-and-app-role.md)). The commerce
engine is Medusa v2 (`2.23.1`), a third-party Node.js application that has no built-in tenant concept. Pooling
tenants inside one Medusa instance would require forking or patching it, and a bug or traffic spike in one store
would affect every other business.

Running one store per tenant raises four operational questions: how each store is configured and seeded without
manual steps, how the control plane discovers each store's URL and storefront publishable API key, how the gateway
routes browser requests to the selected tenant's store without leaking credentials or cookies, and what stays out
of scope until a runtime orchestrator and admin SSO exist.

## Decision

**Store silo and container image**

- Each tenant gets its own Medusa `2.23.1` container and its own PostgreSQL database (`medusa_<tenant>`, service
  name `medusa-<tenant>`). Every tenant runs the same image built from `apps/medusa/Dockerfile`
  (`node:22.22-bookworm-slim`, non-root `node` user, port `9000`, health check `/health`).
- Everything tenant-specific comes from environment variables injected by the Aspire AppHost: `DATABASE_URL`,
  `ONEBIZ_TENANT_NAME`, `MEDUSA_ADMIN_EMAIL`, `MEDUSA_ADMIN_PASSWORD`, and the signing secrets `JWT_SECRET` and
  `COOKIE_SECRET` (generated Aspire parameters, separate for every store so a token issued by one
  tenant's store never verifies on another's). CORS settings default to empty strings because browsers talk only
  to the same-origin gateway.
- Silo isolation avoids noisy neighbours, permits per-tenant upgrades and backups, and makes tenant data deletion
  a clean drop of the container and its database.

**Idempotent self-seeding on startup**

- `apps/medusa/docker-entrypoint.sh` runs `medusa db:migrate`, then `medusa exec ./src/scripts/seed-tenant.js`,
  then `exec medusa start` (so the server becomes PID 1 and receives `SIGTERM` directly). Both preparation steps
  are idempotent, so container restarts converge to the same state.
- `seed-tenant.ts` first ensures the configured admin user exists, then checks whether a publishable API key
  titled `OneBiz storefront` already exists. If it does, seeding exits early. Otherwise it creates the tenant's
  sales channel, store currency (EUR), Europe region and tax regions, stock location, courier shipping option, and
  three starter products with inventory.
- The `OneBiz storefront` publishable key is created and linked to the sales channel last, so its presence means
  "seed complete" and an interrupted seed is retried on the next start. Medusa also auto-creates a
  `Default Publishable API Key` linked to an empty sales channel, so both the seed guard and the control plane look
  up the key by exact title.

**Store registry and registration**

- `commerce_stores` in the control plane stores one row per tenant (`tenant_id` primary key and foreign key to
  `tenants`, `url`, `publishable_key`, `registered_at`, `updated_at`). `url` holds a logical service-discovery
  address (such as `http://medusa-bakery-a`), not a hardcoded host or port.
- The table follows [ADR-003](0003-row-level-security-and-app-role.md): `ENABLE` and `FORCE ROW LEVEL SECURITY`
  with the standard `app.tenant_id` policy, a matching EF Core query filter, and
  `REVOKE INSERT, UPDATE, DELETE ... FROM onebiz_app`. The API role can only read the current tenant's store;
  isolation tests verify both tenant filtering and write rejection.
- `OneBiz.MigrationService` (`CommerceStoreRegistrar`) populates `commerce_stores` on its owner connection after
  applying migrations and dev seed data. The AppHost waits for each store container (`WaitFor`) and passes its
  service reference, logical URL, and per-store admin credentials (`Commerce:Stores:<slug>:*`, password stored as
  a persisted Aspire parameter).
- `MedusaStoreAdmin` logs in to each store (`POST /auth/user/emailpass`), reads
  `GET /admin/api-keys?type=publishable&title=OneBiz%20storefront&fields=id,title,token,revoked_at`, picks the
  active (non-revoked) exact-title match, and upserts the row. Passwords, admin tokens, and upstream error bodies
  are never copied into logs or exceptions.
- Neither the publishable key nor the logical store URL is a secret: storefronts embed publishable keys in client
  requests (Medusa scopes them to a sales channel), and the URL is an internal service name. Platform
  `GET /api/tenant` therefore returns them in the `commerce` field alongside the active plan.

**Gateway forwarding**

- `OneBiz.Gateway` (`CommerceProxy`) forwards `/apps/commerce/store/{**rest}` to `/store/{rest}` (and `/store` for
  the root) using YARP direct forwarding (`IHttpForwarder`) and a single shared `SocketsHttpHandler` with cookies,
  redirects, proxies, and automatic decompression disabled.
- The route requires the `module:commerce` authorization policy, tenant plan rate limiting
  ([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)), and the `X-CSRF: 1` header (`BffPaths.IsApiCall`
  includes `/apps/commerce/store`).
- The tenant comes from the server-side BFF session. Store URL and publishable key come from the request's cached
  entitlements snapshot (`RequestTenantEntitlements`, backed by Platform `GET /api/tenant` and HybridCache), so
  forwarding adds no extra call to the Platform. The logical URL is resolved to a concrete endpoint through .NET
  service discovery (`ServiceEndpointResolver`).
- `CommerceStoreTransformer` clears the incoming `Host` header, strips browser `Cookie`, `Authorization`, `X-CSRF`,
  `X-Tenant-Id`, and any client-supplied `x-publishable-api-key`, injects the tenant's registered
  `x-publishable-api-key`, and strips `Set-Cookie` from store responses so store cookies never land on the gateway
  origin.
- Failure responses are uniform `application/problem+json`: `404` when the tenant has no registered store, `503`
  when service discovery resolves no endpoint, and `502` when forwarding fails before the response starts (replacing
  YARP statuses such as `504` without leaking upstream details).

**Out of scope for now**

- **Stores for self-service signup.** The `tenant.created` event ([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md))
  stays queued in `provisioning.tenants`. Dynamic store creation needs a runtime orchestrator such as Kubernetes to
  create databases and containers on demand; the Aspire AppHost topology is static. Signed-up tenants have no
  `commerce_stores` row and receive `404` from `/apps/commerce/store/**`.
- **Medusa Admin through the gateway.** `/admin` and `/auth` are not proxied until single sign-on into the store
  admin is implemented in the next ADR.
- **Redis for Medusa.** Medusa's default local event bus and in-memory locking are sufficient while each tenant runs
  one container instance.

## Consequences

- Per-tenant resource cost is high: roughly one Node.js process and one PostgreSQL database per tenant. That fits a
  two-tenant demo and premium isolation tiers; lower tiers at scale would move to a pooled commerce engine
  ([ADR-002](0002-tenant-isolation-models.md)).
- `commerce_stores` can go stale if a store's publishable key is rotated or revoked in Medusa. Re-running the
  migration service refreshes the row, and gateway caches pick up the new value on expiry or invalidation.
- `OneBiz.MigrationService` now waits for every configured store to pass `/health` (migrations plus seeding) before
  finishing and allowing `OneBiz.Platform` to start. Cold starts take longer, and an unhealthy store blocks startup.
- Reusing the cached `GET /api/tenant` snapshot keeps store forwarding fast with no extra Platform hop, at the cost
  of routing changes waiting for entitlement cache expiry unless invalidated.
- Store traffic stays same-origin behind the BFF without opening CORS on Medusa or exposing Medusa admin endpoints
  to browsers.
- Because `commerce_stores` carries `tenant_id`, the catalog test in `tests/OneBiz.IsolationTests` enforces forced
  RLS automatically on every build.

## Alternatives considered

- **Pooled multi-tenancy inside one Medusa instance.** Lowest resource cost, but Medusa has no native tenant model;
  adding tenant scoping across its modules and database would mean maintaining a fork and still risks cross-tenant
  leaks and noisy neighbours. Rejected.
- **Deterministic naming convention in the gateway (no registry).** Deriving `http://medusa-<tenant>` directly in
  the gateway removes `commerce_stores`, but breaks as soon as stores live on different hosts, clusters, or URLs,
  and still leaves the gateway without each tenant's publishable key. Rejected.
- **Store pushing its key to the Platform on startup.** Avoids waiting for stores in the migration service, but
  requires store-to-platform credentials, a privileged registration endpoint, and retry handling when the Platform
  is not ready yet. Rejected.
- **Reading Medusa's database directly from the migration service.** Avoids Admin API login, but couples the
  control plane to Medusa's internal schema and requires credentials to every tenant store database. Rejected.
- **Static YARP routes and clusters instead of `IHttpForwarder`.** Simpler for a fixed upstream like the Platform,
  but cannot select a destination and inject a per-tenant publishable key per request from the cached entitlements
  snapshot. Rejected.
