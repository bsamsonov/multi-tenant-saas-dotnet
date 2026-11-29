# ADR-017: One React shell instead of micro-frontends

- **Status:** accepted
- **Date:** 2026-11-29

## Context

Phase 6 gives OneBiz a user interface. It has to cover two kinds of modules:

- **Core modules** served by our own APIs: Dashboard, Customers (the CRM 360 profile), Reports and Billing, all reading
  `/api/platform/**` through the gateway's BFF; Customers and Reports are behind the plan checks of
  [ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md), Dashboard and Billing are open on every plan.
- **Two OSS apps that ship their own admin frontends:** the Medusa admin, a React SPA served by the Medusa container
  behind `/apps/commerce/app/**` on the app origin ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md)), and the
  Orchard Core admin, server-rendered on the tenant site origin `https://{slug}.dev.localhost:7010/admin`
  ([ADR-014](0014-single-sign-on-into-the-site-admin.md), [ADR-016](0016-one-browser-origin-per-tenant-site.md)).

The question is how these are composed for the user. One option is a single shell SPA that owns the core pages and
links out to the OSS admins. The other is micro-frontends, where every module ships its own frontend and a host
composes them at runtime (Module Federation or import maps, single-spa, web components, or iframes).

Constraints that shape the answer:

- One team, one repository and one release train in the POC; no module is owned by a separate frontend team.
- The OSS admins cannot be turned into federated remotes without forking them: their bundles, routers and React
  versions belong to upstream releases.
- The browser holds no tokens ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md) and the BFF design): the UI
  must work with the gateway's cookie session, the `X-CSRF: 1` header and the selected tenant stored server-side.
- The session cookie is shared by every tab, so one tab can switch the tenant under another. The UI and the gateway
  together must make sure a tab never reads or changes a tenant it does not show.

## Decision

OneBiz has one shell SPA, `web/shell`, served by the gateway on the BFF origin. Core module pages are code inside the
shell. The OSS admins stay separate applications that the shell opens in a new tab, with the tenant named in the
launch link and checked by the gateway.

**One shell, modules declared in code**

- `web/shell` is Vite + React + TypeScript, tested with Vitest (`npm test`). Modules are declared in
  `web/shell/src/modules.ts` as `ModuleInfo` (`id`, `title`, `path`, `entitlement`): `dashboard` (`/`), `crm` (`/crm`),
  `commerce` (`/commerce`), `website` (`/website`), `reports` (`/reports`), `billing` (`/billing`); `entitlement` is the
  plan module code, `null` for always-open modules.
- Routing has no router package: `web/shell/src/router.ts` reads `window.location.pathname` and navigates with
  `history.pushState`; `AppLink` (`web/shell/src/components/AppLink.tsx`) handles plain primary clicks inside the shell
  and leaves modified clicks and other targets to the browser.
- Pages (`web/shell/src/pages/*`) call our APIs through `apiFetch`; there are no separately deployed frontends per
  module.

**Served by the gateway, production build only**

- `ShellEndpoints` (`src/OneBiz.Gateway/Shell/ShellEndpoints.cs`) serves the build from `Shell:Root` (`ShellOptions`,
  an absolute path; not set means no shell). In run mode `src/OneBiz.AppHost/AppHost.cs` adds the `shell` resource
  (`AddJavaScriptApp("shell", "../../web/shell", "watch")`, which runs `vite build --watch`) and passes
  `Shell__Root` = `web/shell/dist` to the gateway. There is no Vite dev server behind the gateway: the shell is served
  under the same CSP as in production. After an edit the page is reloaded by hand.
- Middleware order in `src/OneBiz.Gateway/Program.cs`: `UseShellFiles` (static files, before routing, CSRF and
  authentication), `UseRouting`, `UseShellIndex`, `UseBffCsrfHeader`, `UseAuthentication`, `UseTenantPrecondition`,
  `UseCommerceAdminLaunchCheck`, `TenantPlanMiddleware`, `UseRateLimiter`, `UseAuthorization`.
- `ShellPaths` (`src/OneBiz.Gateway/Shell/ShellPaths.cs`) is one list of reserved first segments (`api`, `bff`, `apps`,
  `sites`, `signin-oidc`, `signout-callback-oidc`, `health`, `alive`, `assets`), case-insensitive. Static files are
  never served below a reserved prefix except the build's own `/assets`.
- `index.html` is not an endpoint. `UseShellIndex` answers only when routing matched no endpoint, for GET or HEAD, for a
  client route (not reserved, no file extension in the last segment) and an `Accept` that is a well-formed list naming
  `text/html` with a quality above zero (`*/*` alone does not count). Matched endpoints keep their 401, 403 or 404,
  and routing's 405 keeps its `Allow` header. A missing `index.html` answers `503` with `Retry-After: 2` ("Shell is not
  built yet.").
- Caching: `index.html` and other root files `no-cache`, fingerprinted `/assets/**` `public, max-age=31536000, immutable`.

**Security headers on shell responses**

- Every shell response (HTML and assets) carries `ShellEndpoints.ContentSecurityPolicy`:
  `default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self';
  object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'`, plus
  `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin` and `X-Frame-Options: DENY`.
- The shell therefore has no inline scripts or styles; Vite's default build emits them as files under
  `/assets/`, and `web/shell/vite.config.ts` documents the requirement. Proxied responses and BFF endpoints do not get these headers.

**Session through the BFF, no tokens in the browser**

- `web/shell/src/api/http.ts` is the only way the shell talks to the server: same-origin paths only,
  `credentials: 'same-origin'`, `X-CSRF: 1` on every call.
- `web/shell/src/session/session.ts` bootstraps with `GET /bff/user` (`BffUser`: `userId`, `userName`, `email`,
  `tenant`, `tenants`, `logoutUrl`, `isTenantAdmin`). A 401 at bootstrap means anonymous; a later 401 raises
  `SessionExpiredError` and a top-level navigation to `/bff/login?returnUrl=...`. The loop guard is time-based only:
  the `sessionStorage` key `onebiz.relogin` holds the last attempt, and a second attempt within `RELOGIN_WINDOW_MS`
  (30 s), or without working storage, stops with "Your session has ended. Sign in again." A marker from the future is
  stale, and a successful bootstrap does not clear the marker.
- A `403` problem `https://onebiz.dev/problems/module-not-in-plan` from the gateway's entitlement check
  ([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)) becomes `ModuleNotInPlanError` (`module`,
  `currentPlan`, `upgradeTo`, `upgradeUrl`), which drives the plan badge and the upgrade prompt of the module page.

**Selected tenant outside the authentication ticket**

- `SessionTenantStore` (`src/OneBiz.Gateway/Auth/SessionTenantStore.cs`) keeps the selection under
  `onebiz:session-tenant:{sessionId}` with a sliding expiration equal to the cookie lifetime (8 hours). The initial
  tenant is written at login (`OnTicketReceived`).
- `DistributedCacheTicketStore` strips the selection from every ticket it writes (`StoreAsync`, `RenewAsync`) and
  puts the stored one back on `RetrieveAsync`; a ticket without a session id is not loaded (the user logs in again).
- `POST /bff/tenant` checks membership (`403` otherwise) and writes only the selection; the ticket and its tokens are
  not rewritten.
- A token refresh (`TokenRefresher`) clears the selection when the refreshed access token no longer shows membership
  in the selected tenant, and only while the store still holds that tenant (`ClearIfAsync`). This compare-and-remove
  is not atomic; a switch made in another tab at the same moment can be lost, and the next `/api` call with the old
  header gets `409` with `currentTenant: null`.
- Reason: the ticket is rewritten on every renewal and token refresh with the snapshot the renewing request loaded.
  With the selection inside it, a late renewal of an older snapshot could restore the previous tenant after a switch
  (lost update).

**Tenant precondition on API calls**

- `apiFetch` requires a `tenant` option for every `/api` path and sends it as `X-OneBiz-Tenant` (`null` on purpose for
  tenant-independent calls such as the plan catalog).
- `TenantPreconditionMiddleware` (`src/OneBiz.Gateway/Bff/TenantPreconditionMiddleware.cs`) removes the header from
  every request on the app listener and checks it only for authenticated `/api/**` calls: a repeated, blank or over
  64-character value is `400`; a value other than the session's selection is `409` problem
  `https://onebiz.dev/problems/tenant-mismatch` with `expectedTenant` and `currentTenant` and `Cache-Control: no-store`,
  before any plan lookup, rate-limit permit, entitlement call or proxying. No header means the previous behaviour
  (curl, scripts, signup). The website proxy also drops the header.
- The shell reconciles through one serialized `/bff/user` chain in `session.ts`: any number of 409s start or join one
  chain. It asks again when a 409 named a tenant other than its answer, or when a reload or a switch joined while a
  request was in flight. At the end it shows "The tenant was switched in another tab. You are now working in {slug}."
  only if a 409 or a local switch took part, the final tenant differs from the one shown when the chain started, and
  it is not this tab's own switch target.
- `TenantSwitcher` in the top bar posts `POST /bff/tenant` and reloads the session; switching and plan changes exclude
  each other while pending (`web/shell/src/tenant/TenantProvider.tsx`).

**Deep link from the owner e-mail**

- The order e-mail of [ADR-011](0011-owner-notifications.md) links to
  `{Notifications:AppBaseUrl}/open/{slug}/orders/{id}`, a shell route rendered by `OpenOrderPage`
  (`web/shell/src/pages/OpenOrderPage.tsx`).
- In `web/shell/src/routes.ts` both segments are validated after decoding (slug by the platform's character pattern: 3–40 lower-case letters, digits and inner hyphens; double hyphens and
  reserved slugs are left to the gateway, which answers `400`; order id
  `[A-Za-z0-9_-]{1,64}`), and the target `/apps/commerce/app/orders/{id}?onebiz-tenant={slug}` is built only from them;
  the link has no open `next` or return parameter.
- Current tenant equals the order's: the page opens the target at once with `location.replace`. Another tenant of the
  user: it asks first ("Switch to {slug} and open the order") and navigates only if the reloaded session shows that
  tenant. A tenant the user does not belong to: "Sign in again".

**OSS admins open in a new tab, not in an iframe**

- `CommercePage` and `WebsitePage` link to the admins with `target="_blank"` and `rel="noopener noreferrer"`, only when
  `isTenantAdmin` of `/bff/user` is true. That flag is a hint for the UI; the gateway, the Medusa proxy and the site
  sign-in still decide access.
- `GET /api/platform/tenant` returns `website: { url, adminUrl }` when the active plan has the `website` module
  (`TenantEndpoints.WebsiteLinksOf`), otherwise `null`; the shell accepts only absolute `https:` URLs.
- Framing is not an option: `localhost` and `{slug}.dev.localhost` are different sites, so the Orchard admin's `Lax`
  and `Strict` cookies and the Keycloak sign-in do not work in a cross-site frame.
- Store admin launch: the shell opens `/apps/commerce/app/{,orders,products}?onebiz-tenant={slug}`.
  `CommerceAdminLaunchMiddleware` (`src/OneBiz.Gateway/Commerce/CommerceAdminLaunch.cs`) checks GET/HEAD requests that
  carry `onebiz-tenant`: a repeated or invalid slug (`SiteHosts.IsValidSlug`) is a `400` page; for an authenticated
  user a slug other than the session's selection is a `409` HTML page with no scripts (`default-src 'none'`) and
  nothing is forwarded. On a match `CommerceAdminProxy` compares the checked tenant with the tenant it binds the page to
  once more and removes the parameter from the upstream query.
- `CommerceAdminTenantBinding` injects `admin-tenant-binding.js` into each admin HTML page. Besides adding
  `X-OneBiz-Admin-Tenant` to admin API calls ([ADR-009](0009-single-sign-on-into-the-commerce-admin.md)), it stores the
  launch tenant in `sessionStorage` (`onebiz.admin-tenant`), strips the parameter from the address bar, and when a
  later document of the same tab is bound to another tenant it relaunches with `onebiz-tenant={remembered}`, which ends
  in the 409 page instead of a silent rebind.
- Admin HTML is not frameable: `CommerceAdminLaunch.ProtectFromFraming` sets `X-Frame-Options: DENY` and appends
  `frame-ancestors 'none'` next to Medusa's own CSP, which stays. On the sites origin `WebsiteProxy` does the same for
  the first segments in `FrameProtectedSegments` (`admin`, `signin-oidc`, `signout-callback-oidc`, `Login`,
  `LoginWithTwoFactorAuthentication`, `LoginWithRecoveryCode`, `ExternalLogin`, `ExternalLogins`,
  `ExternalLoginCallback`, `LogOff`, `AccessDenied`, `Users`, `Error`); storefront pages stay embeddable.

## Consequences

- **One origin for shell and API (positive).** The shell and `/bff`, `/api` share `https://localhost:7008`: no CORS,
  a cookie session with `X-CSRF: 1`, and a strict CSP with `connect-src 'self'`.
- **One build and test pipeline (positive).** One package, one Vitest suite and one gateway test suite cover the UI;
  a feature that spans gateway and UI lands in one change.
- **Access rules in one place (positive).** The gateway decides entitlements, roles and the tenant; the shell only
  mirrors them (badges, hidden links) and recovers from `403`, `409` and `401` answers.
- **OSS admins upgraded independently (positive).** Medusa and Orchard Core admins are used as shipped, without forks
  or federation adapters; the gateway adds a launch check, an injected binding script and framing headers next to the forward-auth and
  the blocked admin writes of [ADR-009](0009-single-sign-on-into-the-commerce-admin.md).
- **One deployable for all core modules (negative).** A change to any core module page rebuilds and redeploys the
  whole shell.
- **No shared navigation inside the OSS admins (negative).** The admins open in their own tabs without the shell's top
  bar; returning to the shell means closing the tab (the 409 and 400 launch pages link back to `/commerce`).
- **Two sessions for the site admin (negative).** Signing out of the shell does not end the Orchard admin session on
  the site origin: there is no front- or back-channel logout from Keycloak into Orchard yet
  ([ADR-014](0014-single-sign-on-into-the-site-admin.md)), so it lasts until its own lifetime ends.
- **The shell exists only in run mode (negative).** The AppHost builds the bundle with a local watcher; in publish mode
  there is no shell. Packaging the bundle into the gateway image is a later step.
- **Tenant switcher shows slugs (accepted risk).** `/bff/user` lists tenant slugs only, so the switcher has no
  display names.
- **`website.url` is desired state (accepted risk).** The links come from the plan, not from the site's actual state:
  right after an upgrade the site can still answer `404` until provisioning finishes
  ([ADR-013](0013-desired-state-site-provisioning.md)).
- **`/apps/storefront/**` reads the mutable session tenant (accepted risk).** That redirect to the site admin has no
  launch check: it follows whatever tenant the session holds when the request arrives.

## Alternatives considered

- **Module Federation or import maps (runtime remotes per module).** Each module would be a separately deployed remote
  loaded at runtime. It needs `script-src` entries for remote origins (or one shared origin anyway) and negotiation of
  shared React versions, and the OSS admins are not remotes. Rejected for now; revisit when several teams own core
  modules and need independent releases.
- **single-spa with a root config.** The same costs as federation plus a framework on top of React, with no second
  frontend team to justify it. Rejected; revisit together with federation.
- **Web components per module.** Shadow DOM isolates styles and markup, but not the session, the CSRF header or the
  tenant precondition, which every module would still share; still one team. Rejected.
- **iframes for the OSS admins under the shell chrome.** Blocked by cross-site cookies on the site origin and by
  Keycloak's sign-in in a cross-site frame, and it would need `frame-ancestors` relaxations on both admins and a
  `frame-src` in the shell's CSP. Rejected; the admins are made unframeable instead.
- **Vite dev server proxied by the gateway (HMR).** The dev server's client and its live-reload connection would need
  CSP relaxations that production does not have. Rejected; the watch build is served under the production CSP and the
  page is reloaded by hand.
- **Shell on its own origin with tokens in the browser (SPA with Authorization Code + PKCE).** Needs CORS on the APIs
  and exposes access and refresh tokens to any script on the page. Rejected; the BFF from the first step stays.
