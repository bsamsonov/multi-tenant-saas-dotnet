# ADR-014: Single sign-on into the site admin

- **Status:** accepted
- **Date:** 2026-11-29

## Context

[ADR-012](0012-tenant-websites-on-orchard-core.md) hosts all tenant websites on a single Orchard Core `3.0.1` process
(`src/OneBiz.Website`) using the **Bridge** model and serves them through `OneBiz.Gateway` on a separate sites origin
(`https://localhost:7010/{slug}/`, configured by `Website:PublicOrigin`) that deliberately carries no gateway BFF
session. On the app origin (`https://localhost:7008`), `ModuleRoutes` (`src/OneBiz.Gateway/Entitlements/ModuleRoutes.cs`)
guards `GET /apps/storefront/{**rest}` with the `module:website` entitlement policy
([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)) and redirects (`302`) entitled owners to
`{PublicOrigin}/{selected-tenant}/admin`.

[ADR-013](0013-desired-state-site-provisioning.md) automates creating, disabling, and re-enabling tenant shells via
`PUT /host/api/onebiz/sites/{slug}`. Each provisioned site receives a local `site-admin` user with a random
32-character password that is never stored or logged, leaving site owners unable to sign in to their Orchard Core admin
until single sign-on lands.

For the commerce admin ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md)), `OneBiz.Gateway` acts as a
forward-auth proxy on the app origin and mints per-store tokens via a server-to-server exchange because MIT-licensed
Medusa has neither OIDC nor RBAC. Tenant websites sit in a different position: the sites origin has no BFF session,
Orchard Core runs on ASP.NET Core with native external authentication support, and the site owner already holds an
active Keycloak session from logging in to OneBiz.

Wiring single sign-on into the Orchard Core site admin raises four concrete design questions:

- How to authenticate site owners directly against Keycloak from each Orchard tenant without storing OIDC client
  secrets or mutable provider configuration in Orchard's tenant database, while leaving the internal `Default` tenant
  untouched and failing closed when unconfigured.
- How to enforce the same tenant-admin access rule as the commerce admin
  ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md)) before any Orchard user is created, provision
  `Administrator` users just in time, and prevent an `Administrator` from re-enabling local password login.
- How to keep tenant admin sessions bounded so revoked access is re-evaluated regularly, and how to prevent the
  gateway's sites-origin cookie filter from breaking tenant OIDC callbacks.
- How to converge both new sites and existing pre-SSO sites to the SSO state idempotently through provisioning.

## Decision

Each Orchard Core site tenant acts as an OIDC relying party against Keycloak through a dedicated Orchard module,
`OneBiz.Website.Sso` (`src/OneBiz.Website.Sso/`), which registers a standard ASP.NET Core `AddOpenIdConnect` scheme from
process configuration, enforces the access rule on the back-channel access token before JIT user creation, blocks local
password authentication in code, bounds the admin session cookie, and is converged onto every running site by
`OneBiz.Website.Provisioning`.

**Orchard SSO module, process configuration, and fail-closed behavior**

- `OneBiz.Website.Sso` (`src/OneBiz.Website.Sso/Manifest.cs`, referenced by `src/OneBiz.Website/OneBiz.Website.csproj`)
  declares a dependency on `OrchardCore.Users.ExternalAuthentication`. It is enabled only on site tenants;
  `OneBiz.Website.Sso.Startup` (`src/OneBiz.Website.Sso/Startup.cs`) returns immediately when
  `shellSettings.IsDefaultShell()` is true, keeping the host-only `Default` tenant (`/host`) on its existing local
  `host-admin` authentication without a `OneBiz` scheme.
- OIDC settings come exclusively from process configuration under `OneBiz:SiteSso` (`SiteSsoOptions`,
  `src/OneBiz.Website.Sso/SiteSsoOptions.cs`): `Authority`, `ClientId`, `ClientSecret`, `RequireHttpsMetadata` (default
  `true`), and `SessionLifetime` (default `30` minutes via `DefaultSessionLifetime`, validated `> TimeSpan.Zero`). In
  `src/OneBiz.AppHost/AppHost.cs`, `website` receives `OneBiz__SiteSso__Authority`, `OneBiz__SiteSso__ClientId`
  (`onebiz-sites`), and `OneBiz__SiteSso__ClientSecret` from the persisted Aspire secret parameter `sites-client-secret`
  (`MinLength = 32`, `Special = false`). The client secret is never stored in Orchard's PostgreSQL database or in
  data-protected tenant site settings.
- `Startup.ConfigureServices` registers a plain ASP.NET Core `AddOpenIdConnect` scheme named `OneBiz`
  (`SiteSsoOptions.Scheme`, display name `OneBiz`) without overwriting Orchard's default cookie schemes:
  `SignInScheme = IdentityConstants.ExternalScheme`, `ResponseType = OpenIdConnectResponseType.Code`, `UsePkce = true`,
  `CallbackPath = "/signin-oidc"`, `SignedOutCallbackPath = "/signout-callback-oidc"`, `MapInboundClaims = false`,
  `SaveTokens = false`, `GetClaimsFromUserInfoEndpoint = false`, and
  `TokenValidationParameters.NameClaimType = "preferred_username"`.
- If `SiteSsoOptions.IsConfigured` is false (any of `Authority`, `ClientId`, or `ClientSecret` is missing), `Startup`
  still installs `SiteSignInManager` and `SiteCookieAuthenticationPostConfigure`, logs
  `SiteSsoLog.MissingConfiguration` once per `IShellHost` (guarded by `ConditionalWeakTable<IShellHost, StrongBox<int>>`),
  and registers no OIDC scheme. Because local password login is blocked in code, nobody can sign in to the site admin
  (fail closed) while public site pages continue to be served.

**Shared Keycloak client, PAR, and gateway cookie isolation**

- `infra/keycloak/onebiz-realm.json` defines one confidential client `onebiz-sites` shared by all tenant sites
  (`publicClient: false`, `clientAuthenticatorType: "client-secret"`, secret `${ONEBIZ_SITES_CLIENT_SECRET}`,
  `standardFlowEnabled: true`, `implicitFlowEnabled: false`, `directAccessGrantsEnabled: false`,
  `serviceAccountsEnabled: false`, `frontchannelLogout: false`, `webOrigins: []`). It enforces PKCE `S256`
  (`pkce.code.challenge.method: "S256"`) and sets `redirectUris` and `post.logout.redirect.uris` to
  `${ONEBIZ_SITES_ORIGIN}/*` (resolved in `AppHost.cs` to the gateway's external `sites` endpoint,
  `https://localhost:7010`; Keycloak permits only a trailing wildcard).
- `onebiz-sites` configures `defaultClientScopes: ["basic", "profile", "email", "roles"]` and
  `optionalClientScopes: ["organization"]`. `Startup` requests scopes `openid`, `profile`, `email`, and
  `organization:*`. Plain `organization` returns an empty claim in Keycloak when a user belongs to multiple
  organizations (such as `alice` in `bakery-a` and `bakery-b`), so the wildcard scope is required.
- Because Keycloak advertises Pushed Authorization Requests (PAR), the .NET 10
  `Microsoft.AspNetCore.Authentication.OpenIdConnect` handler uses PAR automatically: the browser redirect carries only
  `client_id` and `request_uri` (verified on the running stand).
- Reaching `https://localhost:7010/{slug}/admin` (directly or via the gateway's `302` redirect from `/apps/storefront/`)
  challenges against `OneBiz` and signs in through Keycloak — silently whenever the browser already holds a Keycloak
  session from the BFF.
- On the sites pipeline, `WebsiteProxy` (`src/OneBiz.Gateway/Proxy/WebsiteProxy.cs`, `IsGatewayCookie`) strips
  `__Host-onebiz` (including chunked `__Host-onebizC<n>`), `.AspNetCore.Correlation.*`,
  `.AspNetCore.OpenIdConnect.Nonce.*`, and `.AspNetCore.Antiforgery.*` in both request (`StripGatewayRequestCookies`)
  and response (`StripGatewayResponseCookies`) directions to isolate the gateway's own BFF login flow across dev ports.
  Using ASP.NET Core's default OIDC cookie names therefore broke callbacks on the running stand even though in-process
  website tests passed without the gateway. `Startup` renames both cookies via `SiteSsoOptions.CorrelationCookieName`
  (`onebiz-site-corr.`) and `SiteSsoOptions.NonceCookieName` (`onebiz-site-nonce.`), each with `HttpOnly = true`,
  `SecurePolicy = CookieSecurePolicy.Always`, and `SameSite = SameSiteMode.None`.

**Back-channel access rule and failure handling**

- In `OpenIdConnectEvents.OnTokenValidated`, `SiteAdminAccess.Evaluate` (`src/OneBiz.Website.Sso/SiteAdminAccess.cs`)
  evaluates access before Orchard signs in or creates a user, using `shellSettings.RequestUrlPrefix` as `siteSlug`,
  `context.TokenEndpointResponse?.AccessToken` (received directly from Keycloak's token endpoint over the TLS back
  channel during code exchange and parsed via `JsonWebTokenHandler.ReadJsonWebToken`), and `context.Principal` (the
  validated ID token).
- Entry requires all of: a non-empty `siteSlug` and `accessToken`, a non-empty `email` with `email_verified` equal to
  `"true"` (case-insensitive) in the ID token, membership in the Keycloak organization whose alias equals `siteSlug`
  (`StringComparer.Ordinal`, supporting string, object-keyed, and array shapes of the `organization` claim), and the
  `tenant-admin` role granted in that same organization (`organization.<slug>.realm_access.roles`, `TenantRoles.HasRole`;
  amended 2026-11-30, see [ADR-009](0009-single-sign-on-into-the-commerce-admin.md)). This matches the rule enforced
  for the commerce admin (`CommerceAdminHandler` / `commerce-admin` in
  [ADR-009](0009-single-sign-on-into-the-commerce-admin.md)) and the platform's `TenantAdminFilter`.
- Denied logins log `SiteSsoLog.AccessDenied` and call `context.Fail(new SiteAdminAccessDeniedException(reason))`.
  `OnRemoteFailure` intercepts the failure: a `SiteAdminAccessDeniedException` (directly or as `InnerException`) returns
  `403 Forbidden` with an access-denied HTML page and creates no Orchard user; any other remote failure (such as a
  missing or tampered correlation cookie or a cancelled Keycloak login) logs `SiteSsoLog.RemoteFailure` and returns
  `400 Bad Request` with an HTML retry link back to `/{slug}/admin`.

**Just-in-time user provisioning and fixed demo subjects**

- Site settings enable silent external auto-registration via `ExternalRegistrationSettings` (`DisableNewRegistrations = false`,
  `NoPassword = true`, `NoUsername = true`, and `NoEmail = true` — all three `No*` flags are required by Orchard Core to
  skip the registration form).
- `SiteExternalLoginEventHandler` (`src/OneBiz.Website.Sso/SiteExternalLoginEventHandler.cs`, implementing
  `IExternalLoginEventHandler`) handles the `OneBiz` provider:
  - `GenerateUserName` builds the Orchard user name from `preferred_username`, keeping only characters allowed by
    `IdentityOptions.User.AllowedUserNameCharacters` (falling back to `"user"` or `"u"` if empty). If the result
    collides with `site-admin` (case-insensitive) or any existing user name, it appends `-` (when allowed) plus the
    first 6 lowercase hex characters of `SHA-256(sub)` (`ShortSubjectHash`), falling back to numeric suffixes (`2..99`)
    if still taken.
  - `UpdateUserAsync` adds the `Administrator` role on that site tenant whenever absent (`context.RolesToAdd.Add("Administrator")`)
    on every external sign-in — Orchard Core `3.0.1` calls `UpdateUserAsync` unconditionally on external sign-in — and
    copies the `email` claim onto the Orchard `User` with `userManager.SetEmailAsync` when its stored e-mail is empty
    (compensating for `NoEmail = true`).
- In `infra/keycloak/onebiz-realm.json`, demo users `alice` (`11111111-1111-4111-8111-111111111111`) and `bob`
  (`22222222-2222-4222-8222-222222222222`) carry fixed `id` UUIDs. Because the local stand gives Keycloak no data volume
  and re-imports the realm on every start (`AppHost.cs`), regenerating random UUIDs would change `sub`, breaking
  existing Orchard external-login links and colliding on the stored e-mail address.

**Code-enforced local login block and bounded admin sessions**

- `SiteSignInManager` (`src/OneBiz.Website.Sso/SiteSignInManager.cs`) replaces `SignInManager<IUser>` in DI for every
  site tenant (`services.Replace(ServiceDescriptor.Scoped<SignInManager<IUser>, SiteSignInManager>())`) and returns
  `SignInResult.NotAllowed` from all password sign-in paths (`CheckPasswordSignInAsync` and both `PasswordSignInAsync`
  overloads) while leaving external sign-in working.
- Provisioning also sets `LoginSettings.DisableLocalLogin = true`, but only as a UI hint: because the signed-in site
  owner holds Orchard's `Administrator` role, they could toggle `LoginSettings.DisableLocalLogin` back off in the admin
  UI. Enforcing the block in `SiteSignInManager` keeps password login impossible regardless of site settings. The
  `site-admin` user created during setup with an unstored random password
  ([ADR-013](0013-desired-state-site-provisioning.md)) stays in place as an operator break-glass account that can only
  become usable through a code change.
- `SiteCookieAuthenticationPostConfigure` (`src/OneBiz.Website.Sso/SiteCookieAuthenticationPostConfigure.cs`, registered
  as `IPostConfigureOptions<CookieAuthenticationOptions>` so it runs after Orchard Core's own cookie setup) configures
  `IdentityConstants.ApplicationScheme` on site tenants (leaving the `Default` tenant's 14-day sliding cookie
  untouched): `ExpireTimeSpan = ssoOptions.Value.SessionLifetime` (default `30` minutes), `SlidingExpiration = false`,
  `Cookie.MaxAge = null`, and an `OnSigningIn` hook forcing `Properties.IsPersistent = false`,
  `CookieOptions.Expires = null`, and `CookieOptions.MaxAge = null`.
- The deadline is absolute and anchored at the Keycloak sign-in, not at the last cookie issue. `OnTokenValidated` stamps
  `onebiz_sso_at` (UTC, from the tenant's `TimeProvider`) on the external ticket once `SiteAdminAccess` allows the login;
  Orchard's `ExternalLoginSignInAsync` builds the application principal from scratch, so `SiteSignInManager` reads the
  stamp from the external ticket and hands it to the cookie's `OnSigningIn`, which writes it into the application ticket
  with `ExpiresUtc = stamp + SessionLifetime`. A local re-issue without a fresh Keycloak sign-in (for example Orchard's
  `RemoveLogin`, which calls `SignInAsync`) carries the existing stamp forward for the same user instead of opening a new
  window. `OnValidatePrincipal` rejects and signs out a site ticket whose stamp is missing (also tickets issued before this
  feature) or older than `SessionLifetime`. Admin sessions therefore re-evaluate the Keycloak access rule at least every
  30 minutes via a (silent) round trip.
- A token response without a readable access token (`missing_access_token`, `invalid_access_token`, or a missing site
  slug) is a protocol failure (`SiteAdminProtocolFailureException` → 400), not an access denial.

**Provisioning convergence for new and existing sites**

- `OneBizStorefront.recipe.json` (`src/OneBiz.Website.Provisioning/Recipes/OneBizStorefront.recipe.json`) enables
  `OrchardCore.Users.ExternalAuthentication` and `OneBiz.Website.Sso` during setup of newly provisioned sites.
- On every `PUT /host/api/onebiz/sites/{slug}` that results in a running site (new, retried, re-enabled, or already
  running), `SiteProvisioningService.ApplyAsync` (`src/OneBiz.Website.Provisioning/SiteProvisioningService.cs`) brings
  the shell to the desired SSO state:
  - `EnsureSsoFeaturesEnabledAsync` inspects `IShellFeaturesManager.GetEnabledFeaturesAsync()` and enables
    `OneBiz.Website.Sso` with `force: true` (pulling in `OrchardCore.Users.ExternalAuthentication` and reloading the
    shell) only if either feature is absent.
  - `ApplySiteSettingsAsync` writes `LoginSettings` (`DisableLocalLogin = true`), `ExternalLoginSettings`
    (`UseExternalProviderIfOnlyOneDefined = true`), and `ExternalRegistrationSettings` (`DisableNewRegistrations = false`,
    `NoPassword = true`, `NoUsername = true`, `NoEmail = true`) only when a value changed, preserving `PUT` idempotency.
  - Whenever `ExternalLoginSettings` changes, `ApplySiteSettingsAsync` calls
    `IShellReleaseManager.RequestRelease()` because Orchard's `ExternalLoginFormEvents` reads `ExternalLoginOptions`
    from a singleton `IOptions<ExternalLoginOptions>`.
- Existing sites provisioned prior to this change converge automatically on platform boot through `SiteResyncService`
  ([ADR-013](0013-desired-state-site-provisioning.md)).

**Verification**

- `tests/OneBiz.Website.Tests/SiteAdminAccessTests.cs`, `SiteExternalLoginEventHandlerTests.cs`, `SiteSsoOptionsTests.cs`,
  and `SiteSsoTests.cs` verify PKCE and `organization:*` challenges, renamed correlation and nonce cookies,
  `SiteAdminAccess` allow/deny rules (`tenant-admin`, ordinal organization alias matching, verified e-mail), `403`
  denial without user creation vs `400` remote failure with a retry link, JIT user creation and collision hashing,
  `SiteSignInManager` rejecting passwords even when `LoginSettings.DisableLocalLogin` is turned off, `Default` tenant
  exclusion, non-persistent 30-minute non-sliding cookies with post-expiry revocation on re-sign-in, fail-closed missing
  configuration with a single warning and serving public pages, and idempotent convergence of pre-SSO sites.
- `tests/OneBiz.Gateway.Tests/WebsiteProxyTests.cs` verifies that `WebsiteProxy` strips gateway session, correlation,
  nonce, and antiforgery cookies in both directions while preserving Orchard tenant cookies, and that
  `/apps/storefront/` redirects entitled tenants to `{PublicOrigin}/{slug}/admin`.

## Consequences

- **One login with shared authorization rules (positive).** Site owners already signed in to Keycloak reach
  `/{slug}/admin` silently via `/apps/storefront/`, governed by the same organization-membership, `tenant-admin`, and
  verified-e-mail rule as the commerce admin ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md)), with JIT
  `Administrator` provisioning scoped to that tenant shell.
- **Process-owned secrets and tamper-resistant enforcement (positive).** Keeping OIDC configuration and
  `sites-client-secret` in process configuration prevents an `Administrator` from altering identity settings or losing
  the client secret with `App_Data` data-protection keys, while `SiteSignInManager` and
  `SiteCookieAuthenticationPostConfigure` keep local passwords blocked and admin sessions bounded regardless of site
  settings.
- **Idempotent convergence and fail-closed defaults (positive).** Provisioning upgrades existing sites automatically on
  startup resync without disturbing repeated `PUT`s, and unconfigured `OneBiz:SiteSso` fails closed for admin sign-in
  while keeping public pages online.
- **Extra Keycloak client and cookie-name coupling (negative).** Adds another confidential client and persisted Aspire
  secret (`onebiz-sites` / `sites-client-secret`), and depends on custom OIDC cookie prefixes (`onebiz-site-corr.` /
  `onebiz-site-nonce.`) staying disjoint from `WebsiteProxy.IsGatewayCookie`.
- **Up to 30-minute revocation window and local-only sign-out (accepted risk).** Removing a user's organization
  membership or `tenant-admin` role takes effect at the next sign-in, at most `OneBiz:SiteSso:SessionLifetime` (default
  30 minutes) later. There is no back-channel logout from Keycloak into Orchard, and signing out in Orchard clears only
  the local Orchard session while leaving the Keycloak session active so the next visit signs in silently.
- **`tenant-admin` per organization (amended 2026-11-30).** The role was realm-wide and an accepted risk; it is now granted
  by the organization whose alias equals the site slug, so an admin of one tenant who is a plain member of another gets no
  access to the other site.
- **Single Keycloak client with wildcard redirect URI (accepted risk).** All sites share `onebiz-sites` with
  `${ONEBIZ_SITES_ORIGIN}/*`; enforcing per-site redirect URIs would require Keycloak Admin API calls in site
  provisioning.
- **Local user e-mail collision blocks first SSO sign-in (accepted risk).** If an `Administrator` creates a local
  Orchard user with another owner's e-mail address, that owner's first SSO sign-in hits Orchard's link-account page,
  which cannot be completed without local login and requires operator cleanup.
- **Shared browser origin across tenant site admins (open issue — decision pending).** All tenant sites share one
  browser origin (`https://localhost:7010`, [ADR-012](0012-tenant-websites-on-orchard-core.md)), and admin sessions now
  live on that origin. An `Administrator` can publish unsanitized HTML or script on their site; a visitor signed in to
  another tenant's site admin who opens that page runs the script on the same origin, which can send requests to
  `/other-slug/...` (carrying the path-scoped Orchard admin cookie) and read the other tenant's admin responses.
  Path-scoped cookies are not an isolation boundary. Options under consideration are per-tenant origins (host-based
  Orchard tenants such as `{slug}.sites.example`, which also requires per-site redirect URIs because Keycloak wildcards
  are path-only) or a separate admin origin per tenant. Until decided and implemented, do not treat this as
  production-ready multi-tenant isolation.

## Alternatives considered

- **Orchard Core's `OrchardCore.OpenId.Client` module.** Stores provider settings and the client secret inside each
  tenant's site settings, encrypted with the tenant's data-protection keys in `App_Data` — losing the keys loses the
  secret — and exposes per-site OIDC settings through the admin UI where the `Administrator` owner could change them.
  Rejected.
- **Orchard's `SyncPropertiesScript` for claim mapping and role assignment.** Keeps JavaScript in tenant site settings
  editable by the `Administrator` instead of a tested C# rule (`SiteAdminAccess` and `SiteExternalLoginEventHandler`).
  Rejected.
- **Forward-auth through `OneBiz.Gateway` as in [ADR-009](0009-single-sign-on-into-the-commerce-admin.md).** The sites
  origin deliberately carries no gateway BFF session ([ADR-012](0012-tenant-websites-on-orchard-core.md)), and Orchard
  Core would need a custom authentication handler trusting an upstream header. Rejected.
- **One Keycloak client per site.** Gives stronger redirect URI isolation, but site provisioning would need Keycloak
  Admin API rights and full client lifecycle management. Rejected.
- **Syncing Orchard roles from Keycloak claims on every request.** Removes the bounded session-lifetime revocation
  window, but requires a custom cookie validation hook running on every request. Rejected.
