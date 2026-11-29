# ADR-016: One browser origin per tenant site

- **Status:** accepted
- **Date:** 2026-11-29
- **Supersedes:** [ADR-012](0012-tenant-websites-on-orchard-core.md) (URL scheme of tenant sites only; the Bridge and `Default`-tenant parts stay)

## Context

Under [ADR-012](0012-tenant-websites-on-orchard-core.md), all tenant websites shared one browser origin
(`https://localhost:7010/{slug}/`, separated from the BFF app origin `https://localhost:7008` by port and pipeline).
That separated tenant HTML from BFF `/api/**` and `/bff/**` endpoints, but left every tenant site on the same origin as
every other tenant site.

Once [ADR-014](0014-single-sign-on-into-the-site-admin.md) introduced single sign-on into the Orchard Core site admin on
that origin, every tenant's admin session lived alongside every other tenant's public pages. A site `Administrator` can
publish unsanitized HTML or JavaScript (for example with Orchard's HTML sanitizer turned off). If a visitor who is
signed in to another tenant's site admin opens that page, the script runs on the same origin, can send requests to
`/other-slug/...` carrying the other tenant's admin cookie, and can read the responses. Because the browser's
same-origin policy is enforced per origin (scheme, host, and port), path-scoped cookies are not an isolation boundary.
[ADR-014](0014-single-sign-on-into-the-site-admin.md) recorded this shared origin as an open issue blocking
production-grade multi-tenant isolation; this ADR closes that issue.

Moving each tenant site to its own browser origin raises four concrete design questions:

- How to name and configure per-tenant site origins consistently across `OneBiz.Gateway`, `OneBiz.Website`, and
  `OneBiz.Platform` without requiring manual hosts-file edits or extra TLS certificates in local development.
- How to bind Orchard Core tenant shells by host instead of URL prefix, keep the tenant slug available for SSO access
  checks, and migrate existing prefix-based shells without touching their database tables or content.
- How to route the gateway's sites listener by `Host` while rejecting foreign or invalid hosts, blocking internal host
  endpoints, and preserving backwards compatibility for legacy `/{slug}/...` and `/sites/{slug}/...` links.
- How to register per-site OIDC redirect and post-logout URIs on the shared `onebiz-sites` Keycloak client when Keycloak
  does not support host wildcards, without losing concurrent updates or breaking after local realm re-imports.

## Decision

Every tenant website is served at the root of its own browser origin `https://{slug}.{domain}:7010/` (or on the default
HTTPS port in production, `{slug}.sites.<domain>` with a wildcard certificate). Orchard Core shells match by
`RequestUrlHost`, `OneBiz.Gateway` routes the sites listener by `Host` and redirects legacy path links, and
`OneBiz.Platform` registers each running site's exact OIDC redirect and post-logout URIs on `onebiz-sites` via the
Keycloak Admin REST API.

**Per-site origins and shared host naming**

- `SiteHosts` (`src/OneBiz.Contracts/SiteHosts.cs`) owns tenant site host naming and validation across all three
  services: `IsValidSlug` (3–40 lowercase letters, digits, and single hyphens, excluding `ReservedTenantSlugs`),
  `IsValidDomain` and `NormalizeDomain` (lowercase dot-separated DNS labels bounded so `{slug}.{domain}` stays within
  the 253-character DNS limit), `HostFor`, `TryGetSlug`, `IsInDomain`, `ExpandOriginTemplate`, `SlugSettingKey`
  (`"OneBizSlug"`), and `ResolveSlug`.
- Local development defaults to `SiteHosts.DefaultDomain` (`dev.localhost`) on port `7010` (`src/OneBiz.AppHost/AppHost.cs`:
  `SitesDomain = "dev.localhost"`, `SitesPort = 7010`, `sitesOriginTemplate = "https://{slug}.dev.localhost:7010"`).
  `*.localhost` resolves to loopback and the ASP.NET Core dev certificate carries the SAN `*.dev.localhost`, so no hosts
  file or custom certificate is required locally. Production uses `{slug}.sites.<domain>` backed by a wildcard DNS
  record and wildcard TLS certificate.
- Configuration keys across the services:
  - `OneBiz.Gateway` (`WebsitePublicOrigin` in `src/OneBiz.Gateway/Proxy/WebsiteProxy.cs`, defaults in
    `src/OneBiz.Gateway/appsettings.json`): `Website:PublicOrigin` (default `https://localhost:7010`, providing scheme,
    landing host, and public port), `Website:SitesDomain` (default `dev.localhost`), and `Website:ListenerPort` (Kestrel
    target port, defaulting to the public origin port).
  - `OneBiz.Website` (`src/OneBiz.Website/Program.cs`, `src/OneBiz.Website.Provisioning/SiteProvisioningService.cs`):
    `OneBiz:Sites:Domain` (validated at startup with `SiteHosts.NormalizeDomain` so a malformed domain fails fast).
  - `OneBiz.Platform` (`SiteSsoOptions` in `src/OneBiz.Platform/Websites/SiteSsoOptions.cs`, validated on start in
    `src/OneBiz.Platform/Websites/WebsiteProvisioningServices.cs`): `Website:SitesOrigin` (required absolute `http(s)`
    origin template containing `{slug}`, e.g. `https://{slug}.dev.localhost:7010`) and `Website:SitesClientId` (default
    `onebiz-sites`).

**Host-based Orchard Core shells and migration**

- `SiteProvisioningService` (`src/OneBiz.Website.Provisioning/SiteProvisioningService.cs`) configures each site shell
  through `ApplySiteHost` with `RequestUrlHost = SiteHosts.HostFor(slug, _sitesDomain)`,
  `RequestUrlPrefix = string.Empty`, and `settings["OneBizSlug"] = slug` (`SiteHosts.SlugSettingKey`). Persisting the
  slug in shell settings is necessary because it can no longer be read back from `RequestUrlPrefix`.
  `SiteValidation.IsValidSlug` (`src/OneBiz.Website.Provisioning/SiteValidation.cs`) delegates to `SiteHosts.IsValidSlug`.
- On every `PUT /host/api/onebiz/sites/{slug}` for an existing shell, `EnsureHostBasedAsync` checks `RequestUrlHost`,
  `RequestUrlPrefix`, and `OneBizSlug`. Any shell created earlier with a URL prefix is updated to its host and reloaded
  via `IShellHost.UpdateShellSettingsAsync`; only shell settings change, leaving the tenant's database tables, content,
  and users intact.
- `OneBiz.Website.Sso.Startup` (`src/OneBiz.Website.Sso/Startup.cs`) resolves the tenant slug for
  `SiteAdminAccess.Evaluate` via `SiteHosts.ResolveSlug(shellSettings[SiteHosts.SlugSettingKey], shellSettings.RequestUrlPrefix)`.
  With sites mounted at the root of their host, `CallbackPath` (`/signin-oidc`) and `SignedOutCallbackPath`
  (`/signout-callback-oidc`) carry no tenant prefix, and the `400` sign-in failure retry link resolves to `/admin`
  (using `context.Request.PathBase`).
- `src/OneBiz.Website/Program.cs` runs `UseForwardedHeaders` before tenant matching (`IRunningShellTable.Match` with
  `fallbackToDefault: false`), returning `404` when no shell matches or when a non-`Default` shell is not `Running`. A
  non-`Default` shell is served only on its own host (prefix-only shells return `404` until migrated to host-based
  settings). The `Default` tenant remains host-only with prefix `host` and stays internal.

**Gateway sites pipeline by `Host`, legacy redirects, and cookies**

- On the sites listener (selected by `WebsitePublicOrigin.IsSitesListener` in `src/OneBiz.Gateway/Program.cs`),
  `WebsiteProxy.UseWebsiteSitesOrigin` (`src/OneBiz.Gateway/Proxy/WebsiteProxy.cs`) classifies `context.Request.Host`
  through `WebsitePublicOrigin.Match` (`SitesHostKind`):
  - `Site` (`{slug}.{SitesDomain}` with a valid, non-reserved slug and the configured port): forwards the request path
    unchanged to the `website` cluster (`https+http://website`) with `X-Forwarded-Host` (lowercased),
    `X-Forwarded-Proto`, and `X-Forwarded-For`, dropping `X-Forwarded-Prefix`, `Authorization`, `X-Tenant-Id`, `X-CSRF`,
    and gateway cookies in both directions (`StripGatewayRequestCookies` / `StripGatewayResponseCookies`), under
    `AnonymousRateLimiterPolicy`. Requests to `/host/**`, `/health`, `/alive`, `/bff/**`, or double-slash paths are
    blocked locally with `404` (`IsBlockedOnSite`).
  - `Landing` (the bare configured host, e.g. `localhost:7010`): returns `404`, except that legacy path links
    `/{slug}` and `/{slug}/{rest}` with a valid, non-reserved slug (`TryParseLegacyPath`) receive a `302` redirect to
    `https://{slug}.{SitesDomain}:{port}/{rest}` with the query string preserved (`WebsitePublicOrigin.SiteUrl`).
  - `NotASite` (any other name under `SitesDomain`, such as the bare domain, a reserved slug, or nested labels):
    returns `404`.
  - `Foreign` (any host outside the sites origin or with a mismatched port): returns `400 Bad Request`.
- On the app origin (`https://localhost:7008`), nothing is proxied to `OneBiz.Website`:
  - `WebsiteProxy.MapWebsiteProxy` redirects `/sites/{slug}/{**rest}` (`302`) to the tenant's site origin (keeping the
    query string; invalid or reserved slugs return `404`), while `/sites`, `/sites/`, and `/sites/host/**` stay `404`.
  - `ModuleRoutes` (`src/OneBiz.Gateway/Entitlements/ModuleRoutes.cs`) guards `GET /apps/storefront/{**rest}` with the
    `module:website` entitlement policy and redirects (`302`) entitled tenants to `WebsitePublicOrigin.TenantAdminUrl`,
    pointing to `https://{slug}.{SitesDomain}:{port}/admin`.
- Site cookies are host-only (no `Domain` attribute), keeping each site's cookies isolated to its own origin: the
  Orchard admin session cookie uses path `/`, and the renamed OIDC correlation and nonce cookies (`onebiz-site-corr.`,
  `onebiz-site-nonce.`) remain `HttpOnly`, `Secure`, `SameSite=None`, path `/signin-oidc`.

**Keycloak redirect URI registration and startup resync**

- Keycloak allows a wildcard only at the end of a URI path, not in the host component, so a single pattern cannot cover
  all `{slug}.{domain}` origins. `infra/keycloak/onebiz-realm.json` therefore defines `onebiz-sites` with
  `"redirectUris": []` and no `post.logout.redirect.uris` attribute.
- Before pushing a running site to `OneBiz.Website` (`PUT /host/api/onebiz/sites/{slug}`),
  `SiteReconciler.ReconcileAsync` (`src/OneBiz.Platform/Websites/SiteReconciler.cs`) calls
  `ISiteSsoRegistry.EnsureRegisteredAsync` (`KeycloakSiteSso`, `src/OneBiz.Platform/Websites/KeycloakSiteSso.cs`) to
  ensure two exact URIs are registered on `onebiz-sites`:
  - `{SiteOrigin}/signin-oidc` in `redirectUris`.
  - `{SiteOrigin}/signout-callback-oidc` in the `post.logout.redirect.uris` client attribute (entries joined by `##`),
    replacing Keycloak's default `+` / `-` markers with explicit sign-out callbacks so post-logout redirects cannot
    target arbitrary site pages where tenant-authored scripts may run.
- `KeycloakSiteSso` calls `GET /admin/realms/{realm}/clients?clientId=...` and `PUT /admin/realms/{realm}/clients/{id}`
  as the `onebiz-provisioner` service account (`client_credentials`, sharing `KeycloakTokenCache` and
  `KeycloakProvisionerOptions`). In `infra/keycloak/onebiz-realm.json`, `onebiz-provisioner` carries the `kc-admin-api`
  default client scope, and `service-account-onebiz-provisioner` holds the `manage-clients` role on `realm-management`
  alongside `manage-realm` and `manage-users`.
- The update is an idempotent read-modify-write of the full client representation: it skips the `PUT` when both URIs are
  already present, and removes the write-only `secret` field before sending the representation back. A `401` invalidates
  the cached bearer token and retries once; other failures throw `WebsiteProvisioningException` (without copying
  response bodies) so transient `5xx` and network errors retry while `4xx` move to the error queue.
- To prevent concurrent reconciliations of different sites from overwriting each other's updates to `onebiz-sites`,
  `SiteReconciliationLock` (`src/OneBiz.Platform/Websites/SiteReconciliationLock.cs`) adds a global PostgreSQL
  session-level advisory lock (`SitesClientKey = "website-sso-sites-client"`), acquired via
  `lease.AcquireSitesClientAsync` on the same dedicated connection already holding the per-tenant lock. Taking the
  global lock strictly after the per-tenant lock on the same connection avoids both pool exhaustion and lock-order
  deadlocks.
- URIs are never removed when a site is disabled (`desired.Enabled == false` leaves existing registrations intact).
- Because the local stand gives Keycloak no data volume and re-imports `infra/keycloak/onebiz-realm.json` on every
  start (wiping dynamic redirect URIs), `SiteResyncService` (`src/OneBiz.Platform/Websites/SiteResyncService.cs`,
  controlled by `Website:Provisioner:ResyncOnStartup`) reconciles every tenant on startup, retrying transient failures
  so all running sites are re-registered automatically.

## Consequences

- **Browser-enforced isolation between tenant sites (positive).** Giving each site its own origin
  (`https://{slug}.{domain}:7010/`) with host-only cookies closes the open issue from
  [ADR-014](0014-single-sign-on-into-the-site-admin.md): script published by an `Administrator` on one site cannot read
  or call the admin endpoints of another site.
- **Non-destructive migration and link compatibility (positive).** Prefix-based shells move to host-based settings on
  the next provisioning `PUT` without touching tenant data, and legacy `/{slug}/...` and `/sites/{slug}/...` URLs
  redirect (`302`) to the tenant's origin with query strings preserved.
- **Zero local DNS or certificate setup (positive).** Using `dev.localhost` reuses loopback resolution for
  `*.localhost` and the `.NET` dev certificate's `*.dev.localhost` SAN, while startup resync heals Keycloak's ephemeral
  realm import automatically.
- **Provisioning coupling to Keycloak Admin API (negative).** Reconciling a running site now depends on Keycloak's Admin
  REST API under a global advisory lock (`website-sso-sites-client`) before the website `PUT`, and requires
  `manage-clients` on `onebiz-provisioner`.
- **Domain configuration across three services (negative).** Gateway (`Website:PublicOrigin`, `Website:SitesDomain`,
  `Website:ListenerPort`), Website (`OneBiz:Sites:Domain`), and Platform (`Website:SitesOrigin`,
  `Website:SitesClientId`) must agree on the sites domain and origin template.
- **One wildcard DNS record and certificate per environment (accepted risk).** Each deployed environment needs a
  wildcard DNS record (`*.sites.<domain>`) and matching wildcard TLS certificate on a domain separate from the app
  origin.
- **Redirect URI list grows with provisioned sites (accepted risk).** Because URIs are never removed on disable and
  there is no site deletion flow yet, `redirectUris` and `post.logout.redirect.uris` on `onebiz-sites` grow
  monotonically, and each new registration reads and rewrites the full client representation.
- **Admin sign-in unavailable until URI registration completes (accepted risk).** Because `onebiz-sites` starts with an
  empty `redirectUris` list (including after a realm re-import), a site's admin sign-in is rejected by Keycloak until
  reconciliation or startup resync registers its URIs.
- **Keycloak restarted on its own loses the registrations (accepted risk).** Only the local stand re-imports the realm;
  the platform re-registers every running site on its own start, not when Keycloak restarts. Restarting Keycloak alone
  (or a re-import in the middle of a startup pass) leaves sites without redirect URIs until the platform restarts or
  the site is reconciled again. A production realm is not re-imported, so this applies to the dev stand only.

## Alternatives considered

- **Keep path prefixes (`/{slug}/`) with CSP or iframe sandboxing.** Path-scoped cookies are not an isolation boundary
  under the same-origin policy, and CSP/sandboxing does not reliably contain same-origin script when a site
  `Administrator` can author pages and disable sanitization. Rejected.
- **Wildcard redirect URI on the host (`https://*.dev.localhost:7010/signin-oidc`).** Keycloak supports wildcards only
  at the end of a URI path, not in the host component. Rejected.
- **One Keycloak client per site.** Avoids the shared client lock and growing redirect list, but multiplies client
  secrets (requiring per-tenant OIDC configuration instead of one process-level secret) and adds full client lifecycle
  management to provisioning. Rejected.
- **Separate registrable domain per tenant (custom domains).** Gives each tenant its own eTLD+1 site boundary, but
  requires per-tenant DNS and certificate management; deferred as a future extension that can reuse the same host-based
  shell and Keycloak registration mechanism. Rejected for now.
- **Subdomain of the app origin (e.g. `{slug}.app.example`).** Sharing a parent registrable domain with the BFF would
  expose BFF cookies if any were ever scoped to the parent domain and would place tenant-controlled pages in the same
  site boundary as the BFF. Rejected.
