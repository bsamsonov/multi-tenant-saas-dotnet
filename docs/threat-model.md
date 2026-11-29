# Threat model

Scope: the platform as built in this repository and run by the Aspire AppHost on a developer machine. Every control
below names the code that implements it and, where one exists, the test that fails without it. Gaps are stated as gaps.
Categories follow STRIDE (S spoofing, T tampering, R repudiation, I information disclosure, D denial of service,
E elevation of privilege).

## 1. Scope and assets

The assets are tenant data in three isolation models (ADR-002): the control plane in one PostgreSQL database shared by
all tenants and filtered by row-level security (`platformdb`), one Medusa container and database per tenant, and one
Orchard Core shell per tenant with its own table prefix in the shared `website` database. Next to them: BFF sessions
and OIDC tokens (Redis, encrypted with Data Protection), the Keycloak realm and the client secrets of its four
confidential clients (one of them a service account with realm-management roles), per-store Medusa signing and
single sign-on secrets, the RabbitMQ exchange `onebiz.events` that feeds read models and the commission ledger, and the
owner e-mail address in `tenant_notification_settings`.

```
browser ──https──> gateway :7008 (app origin: shell, /bff, /api, /apps)   ──> Platform API ──> PostgreSQL (RLS)
        ──https──> gateway :7010 ({slug}.dev.localhost, tenant sites)      ──> Medusa per tenant ──> own database
                      │  OIDC code flow, refresh, back-channel logout     ──> Orchard Core host ──> website database
                      └──> Keycloak <── Platform (admin REST API: organizations, client redirect URIs)
Redis: sessions, entitlement cache · RabbitMQ: Medusa -> Platform, Platform -> gateway / website provisioning
```

## 2. Trust boundaries

| Boundary | What crosses it | What is trusted |
|---|---|---|
| Browser to gateway, app origin `https://localhost:7008` | `__Host-onebiz` cookie, `X-CSRF: 1`, shell hints (`X-OneBiz-Tenant`, `onebiz-tenant`, `X-OneBiz-Admin-Tenant`) | Only the session; every hint is checked against it or stripped |
| Browser to gateway, sites origin `https://{slug}.dev.localhost:7010` | Anonymous site traffic and the Orchard admin cookies of that site | `Host` selects the site; no BFF session on this listener |
| Gateway to Platform, Medusa, Orchard | Bearer access token + `X-Tenant-Id`; publishable key or Medusa admin token; `X-Forwarded-Host` | Services trust the network and, for Orchard, forwarded headers from loopback |
| Services to data stores | Postgres, Redis and RabbitMQ credentials from Aspire parameters | One Postgres server; RLS only for the control plane role `onebiz_app` |
| Platform to Keycloak admin API | Client-credentials token of `onebiz-provisioner` | The service account's realm-management roles |
| Keycloak to gateway | Signed back-channel logout token over the internal HTTP endpoint | The token signature, not the transport |

## 3. Threats and controls

### Cross-tenant data access

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| I, T | A request in tenant A reads or writes rows of tenant B in the control plane | `TenantConnectionInterceptor` sets `app.tenant_id` on every connection; forced RLS policies (migrations `RowLevelSecurity`, `CommerceStores`, `CommissionLedger`, ...); API connects as `onebiz_app` (`NOSUPERUSER NOBYPASSRLS`, not owner); EF query filters second (ADR-003) | `RowLevelSecurityTests` (incl. `EveryTenantOwnedTableHasForcedRowLevelSecurity`, `EfCoreRawSqlIsStillIsolatedByTheDatabase`) | Session-level setting: correctness depends on the interceptor running on every open (fails closed to no rows) |
| I | The platform takes the tenant from the request | `TenantResolutionFilter`: `X-Tenant-Id` accepted only if listed in the token's `organization` claim, else `403`; the gateway sets the header from the session (`PlatformProxy`) | `TenantResolutionTests` | None known |
| I, T | The storefront proxy reaches another tenant's Medusa store | `CommerceProxy` resolves the store from the session tenant's entitlement snapshot, injects that store's publishable key, rejects dot-segment and encoded traversal (`HasUnsafePathSegment`) | `CommerceProxyTests` (`SwitchingTenantsRoutesToTheOtherTenantsStore`, `TrickyPathsNeverForwardOutsideStore`) | Store registry cached up to 5 minutes (section 4) |
| I | One Orchard site serves another tenant's shell or the `Default` shell | `SiteShellAccess.IsServable`: non-`Default` shells only when running and matched by their own host; prefix-only shells `404` | `SiteHostTests` | Isolation between Orchard shells is in-process (Bridge model) |
| I | Script on one tenant site reads another site's admin pages | One browser origin per site, host-only cookies (ADR-016), gateway strips its own cookies on the sites listener (`WebsiteProxy.IsGatewayCookie`) | `WebsiteProxyTests` (`SiteRoutePreservesWebsiteOwnCookiesWhileStrippingSessionCookie`) | Production needs a registrable sites domain separate from the app domain |

### Tenant spoofing and confusion

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| S | A client supplies `X-Tenant-Id`, `Authorization`, `Cookie`, `x-publishable-api-key`, `x-onebiz-sso-secret` | Stripped and replaced by `PlatformProxy` and `CommerceStoreTransformer`; `WebsiteProxy` strips `Authorization`, `X-Tenant-Id`, `X-CSRF`, rewrites `X-Forwarded-*` | `CommerceProxyTests.ForwardsPathQueryKeyAndPostBodyWhileStrippingBrowserHeadersAndStoreCookies`, `WebsiteProxyTests.SiteHostForwardsPathUnchangedWithSiteHostAndStripsGatewayCredentials` | None known |
| T | A stale tab acts on a tenant the session no longer has selected | `X-OneBiz-Tenant` is a precondition only: `TenantPreconditionMiddleware` answers `409` before plan lookup, rate-limit permit and proxying, and removes the header on every app-listener request | `TenantPreconditionTests`, `web/shell/src/tenantSwitch.test.tsx` | Calls without the header bind to the current selection (by design: curl, scripts) |
| T | An admin tab or link opens the store admin of a different tenant | `onebiz-tenant` query parameter compared with the session (`CommerceAdminLaunch`, `409`/`400` page); `X-OneBiz-Admin-Tenant` from the injected script required on `/apps/commerce/admin/**` (`CommerceAdminTenantBinding.Matches`), stripped upstream | `CommerceAdminProxyTests` (`LaunchForAnotherTenantGets409BeforeAnythingReachesTheStore`, `AdminCallsFromADashboardOfAnotherTenantAreRefusedWithAConflict`) | `/apps/storefront/**` has no such check (section 4) |
| E | A user selects a tenant he is not a member of | `POST /bff/tenant` checks the session's `organization` claims (`BffEndpoints.SwitchTenant`); module and admin handlers re-check the current access token (`TenantClaims.HasMembership`) | `TenantSwitchTests.SwitchToATenantTheUserDoesNotBelongToIsForbiddenAndChangesNothing`, `ModuleEntitlementHandlerTests` | None known |
| T | A late renewal of an old ticket snapshot undoes a tenant switch | Selection kept outside the ticket (`SessionTenantStore`, key fixed at login); `DistributedCacheTicketStore` never writes it | `DistributedCacheTicketStoreTests.ALateRenewalWithAnOldSnapshotNeverUndoesASwitch`, `TenantSwitchTests.ALateSlidingRenewalWithAnOldSnapshotDoesNotUndoASwitch` | Ticket itself can be recreated after logout (section 4) |

### Bypassing the gateway

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| E | A caller reaches the Platform API directly (`https://localhost:7299`, `http://localhost:5260`) | JWT validation (issuer, audience `onebiz-platform`, signature), membership filter, `tenant-admin` policy on CRM, commerce, billing and reports | `TenantResolutionTests.TokenForAnotherAudienceIsUnauthorized` | Plan entitlements (for example `reports`) and rate limits exist only in the gateway: a direct caller with a valid token skips them for his own tenants. `tenant-admin` is realm-wide (section 4) |
| E | A caller reaches a Medusa store directly (host port published by Aspire) | Store API needs only the publishable key (public by design); admin token minting needs the per-store `ONEBIZ_SSO_SECRET` (`timingSafeEqual` in `apps/medusa/src/api/onebiz/sso/token/route.ts`) | `MedusaAdminTokenSourceTests` (gateway side) | Not enforced on the dev stand: the port is reachable from the host (ADR-009); production needs private networking |
| S, E | A caller reaches the Orchard host directly (`https://localhost:7145`) | Site provisioning API requires a `onebiz-site-provisioner` token (audience `onebiz-website`, `azp` checked); site admin requires SSO | `SiteProvisioningTests.AuthenticationRejectsMissingWrongAudienceAndWrongAzpTokens` | `ForwardedHeadersConfiguration` trusts `X-Forwarded-Host` from loopback, so a local caller picks any site and skips the gateway's rate limit and framing headers; `/host/**` (password login of `host-admin`) is reachable |
| I, T | A caller reaches Postgres, Redis or RabbitMQ (Aspire host ports, pgAdmin, RabbitMQ management UI) | Generated credentials (Aspire parameters) | — | No network policy or mTLS anywhere; all Medusa databases and the website database use the Postgres server credentials the AppHost defines (no role per store) |

### Session and browser

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| I | Tokens are stolen from the browser | BFF: tokens only in Redis, Data Protection encrypted (`DistributedCacheTicketStore`); cookie `__Host-onebiz`, `HttpOnly`, `Secure`, `SameSite=Lax`, 8 h sliding (`BffAuthentication`); code flow with PKCE `S256` (realm client) and PAR, which the .NET 10 OpenID Connect handler uses because Keycloak advertises it (ADR-014) | `DistributedCacheTicketStoreTests` | Data Protection key ring is not configured for persistence or sharing (no `PersistKeysTo...`) |
| T | Cross-site request forgery | `CsrfHeaderMiddleware`: `X-CSRF: 1` on `/api`, `/bff` fetch calls and the store proxy; no CORS; Medusa admin unsafe calls need same-origin `Origin` or `Sec-Fetch-Site`; logout needs `sid` | `CommerceAdminProxyTests.UnsafeAdminCallsRequireTheGatewaysOwnOrigin`, `RateLimitingBehaviorTests.MissingCsrfHeaderRejectsBeforePlanLookupAndLeavesTheTenantBucketUntouched` | None known |
| T, I | Script injection or framing of the shell and admins | Shell CSP without inline script, `frame-ancestors 'none'`, `X-Frame-Options: DENY`, `nosniff` (`ShellEndpoints`); admin HTML and site admin/login paths unframeable (`CommerceAdminLaunch.ProtectFromFraming`, `WebsiteProxy`); uploads sandboxed and downloaded (`CommerceStoreTransformer`) | `ShellTests.RootAndIndexServeHtmlWithTheSecurityHeaders`, `CommerceAdminProxyTests.LaunchedDocumentIsBoundToTheCheckedTenantAndCannotBeFramed` | The Medusa admin SPA runs on the app origin under its own CSP: a script flaw in it acts with the shell's session |
| S | Open redirect after login | `BffEndpoints.LocalOrRoot` accepts only local paths | — (no dedicated test found) | None known |
| R, S | Session outlives a logout elsewhere | Back-channel logout: `BackchannelLogoutValidator` (issuer, audience, signature, event, `sid`, no `nonce`) deletes the session by `sid` | `BackchannelLogoutValidatorTests` | No `jti` replay cache (a replay can only log out again); logout URL is plain HTTP on the dev network |
| E | Revoked membership keeps access | `TokenRefresher` refreshes one minute before expiry (access token 300 s), drops the session if Keycloak refuses, clears a selection whose tenant left the token | `TokenRefresherTests` | Up to one access-token lifetime of stale membership |

### Admin surfaces

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| E | A tenant member enters the Medusa admin | `CommerceAdminHandler`: session tenant, membership and `tenant-admin` in the access token, plus `module:commerce`; JIT user via server-to-server token exchange, token never in the browser (ADR-009) | `CommerceAdminProxyTests.MemberWithoutTheTenantAdminRoleIsForbiddenOnBothRoutes`, `AdminRoleOfAnotherTenantsTokenDoesNotHelpWithoutMembership` | `tenant-admin` is realm-wide and membership is checked separately: an admin of one tenant who is a plain member of another is store admin there too (section 4). Every JIT user is a full store admin; no deprovisioning in Medusa |
| E, R | The Medusa admin mints credentials that outlive the OneBiz session | Writes to API keys, invites, password reset and auth providers refused (`CommerceAdminProxy`, `403` "Managed by OneBiz") | `WritesToApiKeysAndInvitesAreManagedByOneBiz`, `PasswordResetAndAuthProviderWritesAreManagedByOneBiz` | Seed `emailpass` admin per store stays active for registration |
| E | Someone else signs into an Orchard site admin | `SiteAdminAccess`: organization alias equals site slug, `tenant-admin`, verified e-mail; local password login blocked (`SiteSignInManager`); absolute 30-minute session (`SiteSsoSession`); exact redirect URIs per site (`KeycloakSiteSso`) | `SiteAdminAccessTests`, `SiteSsoTests`, `SiteSsoRegistrationTests` | `tenant-admin` is realm-wide: an owner of two tenants is admin of both (ADR-014) |
| E | Abuse of the Keycloak admin API credentials | Separate clients: `onebiz-provisioner` (admin API, `kc-admin-api` scope) and `onebiz-site-provisioner` (no realm roles) | `KeycloakOrganizationsTests` | `onebiz-provisioner` holds `manage-realm`, `manage-users`, `manage-clients`: realm-wide power for a platform compromise |

### Events and async

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| T | A redelivered event is applied twice | Inbox row `(tenant_id, event_id)` in the projection transaction (`CommerceProjection`, `ON CONFLICT DO NOTHING`); outbox for platform events (ADR-005) | `CommerceEventTests.DuplicateEventIdIsIgnoredAndDoesNotOverwriteWithDifferentPayload`, `WolverineOutboxTests` | `inbox_events` grows without retention |
| S, T | A store publishes events for another tenant (`tenant_slug`) | Unknown slugs rejected; writes under RLS for the resolved tenant | `CommerceEventTests.UnknownTenantThrowsAndWritesNothing` | All stores share one RabbitMQ user: a compromised store can publish orders, customers and captures (and thus commission entries) for any tenant (ADR-008) |
| T | Spoofed `tenant.*` or `subscription.*` messages | Gateway only invalidates its cache (`SubscriptionChangedHandler`); site reconciliation treats events as triggers and re-reads state under RLS (`SiteReconciler`) | `SiteSsoRegistrationTests`, `EntitlementGenerationsTests` | Cache churn and extra reconciles only |

### Abuse and availability

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| D | One tenant exhausts shared capacity | Per-tenant token buckets by plan, 30/min for non-members, separate billing bucket, anonymous per-IP bucket on sites (`TenantPlanRateLimiterPolicy`, `BillingRateLimiterPolicy`, `AnonymousRateLimiterPolicy`, ADR-004) | `RateLimitingBehaviorTests`, `TenantPlanRateLimiterPolicyTests` | In memory per gateway instance; no WAF or bot protection |
| D, E | Mass signup of tenants | Realm registration disabled; signup needs a session and validated slug (`SignupEndpoints`), compensation on failure | `SignupTests` | No quota of tenants per user |

### Secrets and supply chain

| STRIDE | Threat | Control (code) | Evidence | Residual risk |
|---|---|---|---|---|
| I | Secrets leak from the repository | Client, store and database secrets are generated Aspire parameters kept in user secrets; the realm file holds `${ONEBIZ_...}` placeholders | The CI workflow's secret scan (Trivy, fails on any finding) | Demo users `alice`/`bob` with password `demo` in `infra/keycloak/onebiz-realm.json` (local only) |
| T | A dependency or action is tampered with | The CI workflow pins actions and the scanner image by SHA, gates on critical fixable vulnerabilities, produces an SBOM; lock files for npm and NuGet | The CI workflow | Container base images of Medusa and infrastructure are not scanned as images |

## 4. Known gaps and accepted risks

- **Orchard admin outlives the shell logout.** The `onebiz-sites` client has no front- or back-channel logout; the site
  admin cookie lasts until its 30-minute deadline (ADR-014, ADR-017).
- **`/apps/storefront/**` follows the mutable session tenant** (`ModuleRoutes`): no launch check like the store admin,
  so a stale tab is redirected to the currently selected tenant's site admin (where SSO still applies the access rule).
- **A ticket deleted by logout can be recreated.** `DistributedCacheTicketStore.WriteAsync` uses an unconditional
  `IDistributedCache.SetAsync` (no `SET XX`), so a renewal in flight during logout writes the ticket back. It comes back
  without a tenant selection (`ARenewalNeverRecreatesASelection`), but with valid tokens until the refresh is refused.
- **`SessionTenantStore.ClearIfAsync` is a non-atomic compare-and-remove** (called by `TokenRefresher`); a switch between
  read and remove is lost and the user picks a tenant again.
- **Store registry cached 5 minutes without invalidation.** The commerce URL and key travel in the tenant entitlement
  snapshot (`EntitlementOptions.Expiration`); only subscription changes advance the generation.
- **Services trust the internal network.** Platform, Medusa, Orchard, Redis, RabbitMQ and Postgres have host ports on
  the dev stand; Orchard trusts forwarded headers from loopback; Keycloak calls the gateway over plain HTTP.
- **`tenant-admin` is a realm role, not a role per tenant.** The gateway (`CommerceAdminAuthorization`) and the
  platform policy (`OneBiz.Platform/Program.cs`) check the role and the membership separately. A user who is
  `tenant-admin` because of one tenant and a plain member of another is admin in both: store admin, site admin, CRM,
  billing, reports and plan changes. The demo realm avoids the case (alice owns both her tenants, bob has no role).
- **Plan entitlements are enforced only in the gateway.** The platform checks membership and role, not the plan.
- **Shared credentials across silos.** One RabbitMQ user for all stores; one Postgres server login for all Medusa and
  website databases.
- **Data Protection keys are local to each gateway process.** No shared key ring: multiple instances cannot read each
  other's sessions, and a lost key ring ends all sessions.
- **The Medusa admin SPA is third-party code on the BFF origin.** It is the one place where non-shell script runs next
  to the session cookie.
- **Dev TLS and names.** The .NET dev certificate and `*.dev.localhost`; no HSTS, no certificate pinning.
- **No WAF, bot protection or signup quota.** Payments use Medusa's system default provider (no real money moves).

## 5. What would change for production

1. Private networking for every service behind the gateway (network policy, then mTLS or workload identity), no host
   ports, and the platform enforcing plan entitlements itself so the gateway is not the only gate.
2. Per-store credentials: one RabbitMQ user per store with topic permissions on its own slug (or signed envelopes), one
   Postgres role per store database, and the Orchard host connecting with a role limited to the website database.
3. Narrow the Keycloak service account to organization-scoped fine-grained permissions; per-organization admin roles
   instead of the realm-wide `tenant-admin`.
4. A shared, protected Data Protection key ring and a distributed rate limiter (or limits at the edge, with a WAF).
5. Logout from the shell ends the Orchard admin session (back-channel logout on `onebiz-sites`), and ticket writes that
   cannot resurrect a deleted session (conditional `SET XX` or a version check).
6. A launch check for `/apps/storefront/**` and invalidation of the store registry when a store is provisioned or rotated.
7. Real certificates, a registrable sites domain apart from the app domain, HSTS, and image scanning of the containers.
