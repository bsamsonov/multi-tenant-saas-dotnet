# ADR-009: Single sign-on into the commerce admin

- **Status:** accepted
- **Date:** 2026-11-28, amended 2026-11-30 (the role is granted per organization, see Amendment)

## Context

[ADR-007](0007-commerce-store-per-tenant.md) provisions one Medusa v2 (`2.23.1`) store container and PostgreSQL database
per tenant, reachable from browsers only through `OneBiz.Gateway` (`/apps/commerce/store/**`). Admin and auth routes
were left unproxied pending single sign-on.

OneBiz is built around "One Login": a tenant admin already signed in through Keycloak and the gateway BFF must be able
to open their selected tenant's Medusa Admin dashboard without a second set of credentials or a separate login flow.
Medusa's official OIDC provider (`@medusajs/auth-oidc`) and RBAC are Enterprise-licensed (requiring
`MEDUSA_LICENSE_KEY`), while the rest of Medusa v2 is MIT-licensed. OneBiz uses only MIT-licensed Medusa core, so both
single sign-on and role enforcement must be provided by the platform.

## Decision

Use forward-auth in `OneBiz.Gateway` paired with a server-to-server token exchange and just-in-time (JIT) user
provisioning on each Medusa store.

**Gateway as the single policy decision point**

- Every commerce admin route requires two ASP.NET Core authorization policies: `module:commerce`
  ([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)) and `commerce-admin`
  (`CommerceAdminRequirement` / `CommerceAdminHandler` in `src/OneBiz.Gateway/Commerce/CommerceAdminAuthorization.cs`).
- `CommerceAdminHandler` verifies an authenticated server-side BFF session (`__Host-onebiz` cookie backed by Redis), a
  selected tenant stored in session properties (`TenantSelection.Get`, never a browser header), and the
  `tenant-admin` role that the access token's `organization` claim grants in that tenant (`TenantClaims.HasRole`, see Amendment; the role implies the membership). It is
  read from the access token rather than the cookie principal so removals take effect on token refresh.
- Authenticated callers without the `tenant-admin` role in the selected tenant receive `403 application/problem+json`
  with title `"Tenant admin role required"` (`ModuleAuthorizationResultHandler`). Unauthenticated requests follow
  `BffPaths.IsApiCall`: `/apps/commerce/admin/**` returns `401` (fetch calls), whereas `/apps/commerce/app` and
  `/apps/commerce/app/**` are browser navigations and redirect (`302`) to Keycloak login.
- `CommerceAdminProxy` (`src/OneBiz.Gateway/Commerce/CommerceAdminProxy.cs`) maps two forwarding surfaces and reuses
  `CommerceProxy.ResolveStoreAsync` (cached `RequestTenantEntitlements` snapshot + `ServiceEndpointResolver`, returning
  `404` when the tenant has no provisioned store and `503` when no endpoint resolves):
  - `GET` and `HEAD` on `/apps/commerce/app` and `/apps/commerce/app/{**rest}` forward to the same path on the store
    without a bearer token and without tenant plan rate limiting, because loading the admin SPA triggers dozens of
    static asset requests.
  - `/apps/commerce/admin/{**rest}` forwards to `/admin/{rest}` under `TenantPlanRateLimiterPolicy`
    ([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)), injecting `Authorization: Bearer <medusa-jwt>`.
  - `GET` and `HEAD` on `/apps/commerce/static/{**rest}` forward to `/static/{rest}` of the selected tenant's store under
    the `module:commerce` policy only (storefront images are public content: no admin role, no bearer, no rate limit).
    Product images uploaded in the admin are stored by the store's local file provider; `medusa-config.ts` makes their
    public URL `${MEDUSA_BACKEND_URL}/static/...` (through the gateway, not the container's own port), and `OneBiz.AppHost`
    mounts a named volume per store (`medusa-<tenant>-static`) on the upload directory so images survive container
    recreation. Uploaded files are untrusted: every response on this route carries
    `Content-Security-Policy: default-src 'none'; img-src 'self'; sandbox` and `X-Content-Type-Options: nosniff`, and
    is a download (`Content-Disposition: attachment`) unless it is a raster image (PNG, JPEG, GIF, WebP, AVIF; not SVG),
    so an uploaded HTML or SVG cannot run script on the gateway origin with the viewer's session.
- All three routes reject dot segments, backslashes, and deeply nested percent-encoding (`CommerceProxy.HasUnsafePathSegment`,
  `400`) and verify the resolved destination path prefix. `CommerceStoreTransformer` clears `Host`, strips browser
  `Cookie`, `Authorization`, `X-CSRF`, `X-Tenant-Id`, `x-publishable-api-key`, and `x-onebiz-sso-secret`, and strips
  `Set-Cookie` from store responses so Medusa cookies (such as `connect.sid`) never reach the gateway origin.

**Tenant-bound dashboard and refused credential endpoints**

- The selected tenant lives in the session, so a dashboard opened for one tenant would keep working against another
  after the user switches tenants in a second tab. The gateway therefore binds each loaded dashboard to its tenant:
  HTML pages forwarded under `/apps/commerce/app/**` are rewritten (`CommerceAdminTenantBinding`) with an inline script
  that wraps `window.fetch` so same-origin calls to `/apps/commerce/admin/` and `/apps/commerce/auth/` carry
  `X-OneBiz-Admin-Tenant: <tenant>`. The rewritten page is `Cache-Control: no-store`; to be able to rewrite it the
  gateway does not forward `Accept-Encoding` on this route (assets travel uncompressed to the store on the dev network).
  Medusa 2.23.1 sets only `Content-Security-Policy: frame-ancestors 'self'`, which does not restrict inline scripts.
- `/apps/commerce/admin/**` requires that header to equal the session's selected tenant; a missing or different value
  returns `409 application/problem+json` (`The selected tenant changed; reload the commerce admin`, extension `tenant` =
  current selection). The check runs after the authorization policies, so anonymous callers still get `401` and members
  without `tenant-admin` still get `403`. The header is stripped before forwarding. It is a consistency check, not a
  credential.
- Secret API keys and invites created in the Medusa admin would work directly against the store and outlive the OneBiz
  session. The gateway refuses unsafe methods (everything except `GET`, `HEAD`, `OPTIONS`) on `/admin/api-keys[/**]` and
  `/admin/invites[/**]` with `403 application/problem+json` (`Managed by OneBiz`), checked on the upstream path after
  normalisation (per segment, case-insensitive, after percent-decoding); reads stay allowed. The same rule covers
  `/admin/users/{id}/reset-password` and `/admin/users/{id}/auth-providers` (and anything below them), which would
  hand out a password-reset token; the profile update `POST /admin/users/me` stays allowed.

**Server-to-server token exchange and caching**

- `MedusaAdminTokenSource` (`src/OneBiz.Gateway/Commerce/CommerceAdminTokenSource.cs`, a singleton using the named
  `commerce-sso` client with a 5-second timeout and without the default resilience handler: its circuit breaker would be
  shared by all tenants' stores and it would retry the non-idempotent `POST`) reads the
  user's OIDC identity (`sub`, `email`, `email_verified`, optional `given_name`/`family_name`, from the OIDC principal
  with fallback to the access token; a session missing `sub` or `email` fails with `403`) and posts it with the
  `x-onebiz-sso-secret` header to `POST /onebiz/sso/token` on the resolved store endpoint:

```json
{
  "subject": "<keycloak-sub>",
  "email": "alice@example.test",
  "email_verified": true,
  "first_name": "Alice",
  "last_name": "Baker"
}
```

  The store responds with `200 OK` and `{"token": "<medusa-jwt>", "expires_in": 900, "user_id": "user_01..."}`.

- Each store has its own persisted 32-character secret parameter in `OneBiz.AppHost` (`medusa-<tenant>-sso-secret`),
  passed to the store as `ONEBIZ_SSO_SECRET` and to the gateway as `Commerce__Sso__Stores__<tenant>__Secret`
  (`CommerceSsoOptions`, validated on startup so configured secrets cannot be empty). A missing tenant secret returns
  `503`; any upstream error, invalid payload, or transport/timeout failure returns `502` without leaking upstream
  details.
- Issued tokens are cached in local `IMemoryCache` under `commerce-admin-token:<tenant>:<subject>` for
  `min(expires_in - 60 s, 10 min)` (uncached if `expires_in <= 60 s`). Exchanges in flight are coalesced per `(tenant, subject)` in a
  `ConcurrentDictionary` shared because the source is a singleton: parallel SPA requests on cold load share a single
  upstream SSO call and its result or failure. The exchange runs on its own timeout, so a caller that gives up does not
  cancel it for the others, and a slow store of one tenant never delays another tenant.
- The Medusa token never reaches the browser and is never written to Redis. Ending the OneBiz session cuts admin
  access immediately because the BFF session is the only way through the proxy. If a store answers `401` to a forwarded
  admin call (for example after secret rotation or early expiry), `CommerceAdminProxy` evicts the cached token
  (`Invalidate`) so the next request fetches a fresh one; in-request retries are not attempted because request bodies
  cannot be replayed.

**Medusa SSO endpoint and JIT user provisioning**

- `apps/medusa/src/api/onebiz/sso/token/route.ts` sets `AUTHENTICATE = false` and validates `x-onebiz-sso-secret`
  against `process.env.ONEBIZ_SSO_SECRET` with `crypto.timingSafeEqual` (`503` if unset, `401` on mismatch, `400` on
  invalid body). Because the gateway only proxies `/store`, `/admin`, and `/apps/commerce/app`, `/onebiz/**` is never
  reachable from browsers.
- User resolution is idempotent:
  1. Look up an auth identity in `Modules.AUTH` by provider `"onebiz-gateway"` and `entity_id = subject`. If linked to
     a `user_id`, refresh `first_name`/`last_name` when changed and return it.
  2. Otherwise require `email_verified === true` (`403` if unverified). Create (or complete an orphaned)
     `onebiz-gateway` auth identity, then look up a Medusa user in `Modules.USER` by lowercased email. If found, link
     `app_metadata.user_id` to that user and refresh the name—needed because Keycloak re-imports the demo realm on
     every dev start, changing subjects for the same person.
  3. If no user exists for that email, create one via `createUserAccountWorkflow` linked to the auth identity.
  4. Parallel first requests for the same subject in one process share a single resolution (a per-subject in-flight
     map); across processes they race on the unique provider identity, and a failing loser re-queries by provider
     identity (up to five times, 100 ms apart) until the winner's user appears.
  5. If the linked user no longer exists (deleted in the admin), the stale auth identity is deleted and the subject is
     resolved again as a new one (linked by verified email or created) instead of failing for ever.
- The route signs a 15-minute (`900` s) JWT with `generateJwtToken` using the store's `projectConfig.http.jwtSecret`
  and the same payload shape Medusa signs for its own logins (`actor_id`, `actor_type: "user"`, `auth_identity_id`,
  `app_metadata: { user_id }`, `user_metadata: {}`). Medusa's standard
  `authenticate("user", ["session", "bearer", "api-key"])` middleware accepts this bearer token on `/admin/**` with no
  changes to Medusa core.

**Admin SPA hosting and build-time origin**

- `apps/medusa/medusa-config.ts` sets `admin.path = "/apps/commerce/app"`—the exact public path served by the
  gateway—so asset URLs and client-side routes work behind the proxy without rewriting them (only the tenant binding script is
  added to HTML pages, see above).
- `admin.backendUrl` comes from `MEDUSA_BACKEND_URL`, an absolute URL baked into the SPA bundle at `medusa build`
  (`apps/medusa/Dockerfile` defaults to `https://localhost:7008/apps/commerce`, passed as a build arg by
  `OneBiz.AppHost` to match the gateway's `https` launch profile). All tenants behind one gateway origin share a single
  image while keeping runtime secrets per container.

**CSRF protection and SPA logout**

- Cookie-authenticated API calls on the gateway normally require `X-CSRF: 1` (`CsrfHeaderMiddleware`), which the
  third-party Medusa Admin SPA cannot send.
- `BffPaths.IsCommerceAdminApi` exempts `/apps/commerce/admin` and `/apps/commerce/auth` from `X-CSRF: 1`
  (`BffPaths.RequiresCsrfHeader`). Instead, `CsrfHeaderMiddleware` enforces a same-origin check on unsafe methods
  (everything except `GET`, `HEAD`, and `OPTIONS`) before authentication or rate limiting: a single `Origin` header
  must match `{scheme}://{host}` (case-insensitive), or—only when `Origin` is absent—`Sec-Fetch-Site` must be
  `same-origin`; otherwise `403`. This stacks on top of the `__Host-onebiz` session cookie's `SameSite=Lax` policy.
- `DELETE /apps/commerce/auth/session` (invoked by the SPA's logout button) is answered locally by the gateway with
  `204 No Content` without calling the store (still subject to the same-origin check). The only real session is the
  OneBiz BFF session ended at `/bff/logout`. Every other `/apps/commerce/auth/{**rest}` call returns
  `404 application/problem+json` ("Commerce admin sign-in is handled by OneBiz") without reaching the store.

**Verification**

- Gateway tests (`tests/OneBiz.Gateway.Tests/CommerceAdminProxyTests.cs`, `MedusaAdminTokenSourceTests.cs`, and
  `TenantRoleClaimsTests.cs`) cover bearer injection, browser header and `Set-Cookie` stripping, `401` cache eviction,
  same-origin checks on unsafe methods, anonymous `401` vs `302`, `tenant-admin` and organization membership
  enforcement, missing-store `404` / missing-secret `503` / SSO failure `502`, dot-segment rejection, token caching
  with parallel coalescing, and local `/apps/commerce/auth/**` handling.
- End-to-end verification on the running stack (`commerce_admin_check.py`, 19/19 checks alongside 397 passing .NET
  tests) confirmed: anonymous admin API returns `401` and the SPA redirects (`302`) to login; `alice` loads the SPA and
  its assets; `users/me` returns `alice` with a stable user ID on repeat calls (idempotent JIT); switching to `bakery-b`
  yields a distinct Medusa user ID in that separate silo and returns `404` for a `bakery-a` order ID; `bob` (member
  without `tenant-admin`) receives `403`; a foreign `Origin` `POST` receives `403`; and no `connect.sid` cookie reaches
  the browser.

## Amendment (2026-11-30): `tenant-admin` per organization

The original decision checked two independent facts: the realm role in the top-level `realm_access` and the membership in
the selected tenant. A `tenant-admin` of one tenant who was a plain member of another was admin of both. That risk is
closed, in this ADR and in every other place that uses the role:

- **Source of the role.** Each Keycloak organization has a group `admins` with the realm role `tenant-admin`. The mapper
  *Organization Group Membership* with *Add group role mappings* on the clients `onebiz-gateway` and `onebiz-sites` puts
  the role into the access token under `organization.<alias>.realm_access.roles`. The mapper sits on the clients because a
  `clientScopes` section in the realm file replaces all built-in scopes. The ID token and userinfo keep the array of aliases.
- **One parser, three decision points.** `TenantRoles.HasRole` (`src/OneBiz.Contracts/TenantRoles.cs`) accepts the role only
  from the exact organization. `CommerceAdminHandler` checks the session tenant, the platform's `TenantAdminFilter` the
  tenant that `TenantResolutionFilter` resolved (the one RLS uses), `SiteAdminAccess` the site slug. `isTenantAdmin` of
  `GET /bff/user` follows the selected tenant. The role implies the membership.
- **The top-level `realm_access` is never read.** A direct realm role grants nothing, and neither do organization group
  roles that a Keycloak version may repeat there. Negative tests hold this.
- **Signup** creates the group, maps the role and adds the creator (`KeycloakOrganizations.AddAdminAsync`); a failure in any
  step deletes the organization.
- **Rejected:** realm groups per organization (a second copy of the structure, security by group naming), roles in the
  platform database (a runtime dependency and cache for the gateway and the sites, two sources of truth), a custom claim from
  user attributes (authorization data detached from the life cycle of the organization).
- **Limits.** A role change takes effect at the next token refresh in the gateway and at the next sign-in on a site. The
  token grows with the number of organizations. A new tenant reaches its creator with a new login.

## Consequences

- **One login and one authorization model in .NET.** Tenant admins reach their store dashboard with no second login, no
  Keycloak client or redirect URI per store, and no Enterprise-licensed Medusa modules.
- **Immediate revocation.** Revoking the OneBiz session (RP-initiated or back-channel logout) cuts off Medusa admin
  access immediately because the Medusa JWT never leaves the gateway.
- **Every JIT user is a full store admin.** MIT-licensed Medusa has no RBAC, so access must stay restricted in the gateway
  to the `tenant-admin` role of the selected tenant.
- **No Medusa user deprovisioning.** Users removed from a tenant or demoted from `tenant-admin` remain in Medusa's
  database; the records are stale but unusable without gateway access.
- **Shared-secret trust boundary.** Each store trusts any caller presenting its `ONEBIZ_SSO_SECRET` to mint admin
  tokens. In local development the store container port is still published on localhost: direct access with the shared
  secret, or with a credential that already exists in the store, bypasses the gateway and its checks. Production
  deployments keep stores on a private network.
- **Credentials are managed outside the Medusa admin.** Tenant admins cannot create API keys or invites, or reset passwords or change auth providers of users, there (`403`),
  so no credential outlives the OneBiz session; the cost is that these features of the Medusa admin are unavailable.
- **A dashboard belongs to one tenant.** After switching tenants, an older tab fails with `409` until it is reloaded.
  Admin pages and assets pass through the gateway uncompressed, and a page without a `<head>` or `<script` tag would
  load unbound and be refused.
- **Seed admin credentials remain.** The per-store emailpass admin (`MEDUSA_ADMIN_EMAIL` / `MEDUSA_ADMIN_PASSWORD`)
  stays active for `OneBiz.MigrationService` store registration ([ADR-007](0007-commerce-store-per-tenant.md)).
- **One admin build per gateway origin.** Because `MEDUSA_BACKEND_URL` is baked into the SPA at `medusa build`,
  changing the public gateway origin requires rebuilding the Medusa image.
- **Inert SPA login screen after in-app logout.** Clicking Medusa's own logout button calls
  `DELETE /apps/commerce/auth/session` (`204`) and navigates to the SPA's login form, which cannot sign in because
  emailpass is not proxied; the real logout is `/bff/logout`.

## Alternatives considered

- **Custom Medusa auth provider (`AbstractAuthModuleProvider`) running OIDC Authorization Code flow against Keycloak
  with a login widget.** Medusa would issue its own session cookie, which is preferable only if Medusa must operate
  without the gateway. It requires a Keycloak client or redirect URI per store (or wildcard URIs), duplicates tenant and
  role checks in TypeScript, exposes `/auth/**` through the gateway, and adds a second redirect dance and session to
  revoke. Rejected.
- **Medusa Enterprise OIDC provider (`@medusajs/auth-oidc`).** Built-in OIDC integration, but requires a commercial
  Enterprise licence (`MEDUSA_LICENSE_KEY`). Rejected.
- **Shared demo admin credentials injected by the gateway.** Avoids the SSO endpoint and JIT provisioning, but removes
  per-user identity and audit attribution in the store. Rejected.
- **Gateway minting Medusa JWTs directly with each store's `JWT_SECRET`.** Avoids calling the store to sign tokens,
  but couples the gateway to Medusa's internal token payload format and user IDs, and JIT user creation/lookup would
  still require a call to Medusa. Rejected.
