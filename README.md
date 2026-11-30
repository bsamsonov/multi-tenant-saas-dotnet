# OneBiz: multi-tenant SaaS platform on .NET, built from open-source parts

A working prototype of the platform layer you need when you turn several independent
open-source applications into **one SaaS product: one login, one subscription, one UI,
strict tenant isolation.**

Small businesses get a store, a CRM view of their customers, and a website builder.
Business features are kept thin on purpose. The platform layer is what this project is about:
identity, tenants, plans and module entitlements, billing, integration events, isolation.

> **Status:** work in progress. See [Roadmap](#roadmap). Sections marked *planned* are not built yet.

---

## The one thing to look at (demo)

Start the stand (see "Local development"), open `https://localhost:7008` and log in as `alice` / `demo`.
`bakery-a` and `bakery-b` are seeded, each with its own Medusa store and database.

1. Sign up a new business with Platform `POST /api/tenants` (`{ "slug": "bakery-c", "name": "Bakery C" }`).
   The control plane creates the tenant record on the **Free** plan and an organization in Keycloak; the new tenant
   shows up in the tenant switcher after the next login (`/bff/login`, no password prompt). Commerce stores are declared in the AppHost, so a tenant created at runtime gets
   `404` from commerce until a store is added there.
2. Log in once and move between the CRM, the Medusa store admin and the Orchard site admin without logging in again.
3. In `bakery-a` on Free, open **Website** and get an upgrade prompt (its API answers `403`). Upgrade to **Growth** and the module
   opens at once; the platform provisions the tenant's site at `https://bakery-a.dev.localhost:7010/`.
4. Buy something on the tenant's site (`https://bakery-a.dev.localhost:7010/`: browse the catalog, add to the cart, check out; the
   order lands in the tenant's Medusa store) or through the store API behind the gateway (`/apps/commerce/store`). The
   `order.placed` event updates Customer 360, a captured payment adds a commission entry at the plan's rate, and the owner gets
   an email (MailPit).
5. Switch to `bakery-b`. None of A's data is visible. Comment out `ENABLE ROW LEVEL SECURITY` in the
   `RowLevelSecurity` migration and watch `tests/OneBiz.IsolationTests` fail.
6. Open the Aspire dashboard: the trace of the captured payment runs from the Medusa store through RabbitMQ to the platform
   handler and the ledger insert, the trace of the placed order ends in the notification handler, and every platform span carries `onebiz.tenant_id`
   (`aspire otel traces platform --search <order id>`).

---

## Architecture

```
           React + TypeScript shell: app switcher, tenant switcher, unified navigation
                                   │  HttpOnly cookie
                                   ▼
      ┌───────────── OneBiz.Gateway (ASP.NET Core + YARP, BFF) ─────────────┐
      │ OIDC login → Keycloak · tokens in Redis · silent refresh             │
      │ tenant resolution · module entitlement check · per-plan rate limits  │
      └──────┬──────────────────┬────────────────────┬──────────────────────┘
             │                  │                    │
    OneBiz.Platform (.NET)   Medusa (Node.js)     Orchard Core (.NET)
    control plane:           one instance per     multi-tenant sites,
    tenants, plans,          tenant (silo)        OIDC client,
    subscriptions,                │               OneBiz.Storefront module
    entitlements, billing,        │ subscribers
    Customer 360, reports         ▼
           ▲──────── RabbitMQ: order.placed, customer.created,
           │                   subscription.changed, tenant.created
           ▼
    PostgreSQL (RLS by tenant_id) · Redis · Keycloak (Organizations) · MailPit
```

### Three isolation models in one system

| Component | Model | How |
|---|---|---|
| Control plane (own code) | **Pool** | shared DB, `tenant_id` on every row, PostgreSQL Row-Level Security plus EF Core query filters |
| Website builder (Orchard Core) | **Bridge** | one app, separate DB or table prefix per tenant, using Orchard's built-in multi-tenancy |
| Commerce (Medusa) | **Silo** | one container and database per tenant, provisioned by the control plane |

### Data ownership

| Entity | Source of truth | Consumers |
|---|---|---|
| Tenant, Plan, Subscription, Entitlement | Platform | Gateway (cache), Keycloak (claims) |
| User identity / tenant roles | Keycloak / Platform | Medusa, Orchard (JIT provisioning) |
| Product, Order, Payment, Customer | Medusa | Platform (Customer 360, reports), Orchard (storefront via Store API) |
| Page, Content | Orchard Core | n/a |
| Commission ledger, Invoice | Platform | n/a |

### Plans and entitlements (illustrative)

| Plan | Price / month | Transaction fee | Modules |
|---|---|---|---|
| Free | 0 | 1% | CRM, Products & orders, 1 user |
| Growth | 29 | 0.5% | + Inventory, Website / storefront |
| Pro | 99 | 0.5% | + Integrations (webhooks), reports |
| Business | 199 | 0.25% | + Custom roles |
| Enterprise | custom | custom | + Public API, data import |

---

## Why these open-source projects

| Project | License | Role | Why |
|---|---|---|---|
| [Medusa v2](https://github.com/medusajs/medusa) | MIT (core) | Commerce: catalog, orders, payments | Modular headless commerce. Shows a non-.NET app (Node.js) behind a .NET platform. RBAC and SSO are in Medusa's Enterprise edition, so the platform provides them instead |
| [Orchard Core](https://github.com/OrchardCMS/OrchardCore) | BSD-3-Clause | Website builder / storefront | .NET, built-in multi-tenancy and OIDC client. Extended with our own module, not a fork |
| [Keycloak](https://www.keycloak.org/) | Apache-2.0 | Identity, SSO | Organizations feature maps to tenants inside a single realm |
| [YARP](https://github.com/dotnet/yarp) | MIT | Gateway / BFF | Reverse proxy as an ASP.NET Core library, so auth and entitlements stay in C# |

Considered and rejected (license or fit): nopCommerce (nopCommerce Public License: AGPLv3 plus a mandatory "powered by nopCommerce" link on every screen),
Smartstore and GrandNode (copyleft), Twenty CRM and Lago (AGPL-3.0 network clause), Odoo (too heavy for a prototype).
Details: `docs/oss-license-register.md` *(planned)*.

---

## Tech stack

.NET 10 (LTS) · ASP.NET Core Minimal APIs · EF Core + Npgsql · YARP · .NET Aspire · PostgreSQL · Redis ·
RabbitMQ + Wolverine · Keycloak 26 · Medusa v2 · Orchard Core · React + TypeScript + Vite · xUnit + Testcontainers ·
GitHub Actions · Trivy · Syft.

## Running locally

Prerequisites: .NET 10 SDK (10.0.4xx, pinned in `global.json`), Docker with the `buildx` plugin (Aspire builds a small network tunnel image),
Node.js 22.22+ or 24.15+ (Medusa from step 3, the React shell from step 6; the shell's toolchain needs these lines).

```bash
dotnet run --project src/OneBiz.AppHost
```

The console prints the Aspire dashboard URL. It starts PostgreSQL (+ pgAdmin), Redis, RabbitMQ (+ management UI),
Keycloak with the `onebiz` realm imported from `infra/keycloak/`, MailPit, and the Platform and Gateway services.
Keycloak is served over HTTPS with the ASP.NET Core dev certificate on `https://localhost:8080`.

Open the gateway at `https://localhost:7008` and log in. Demo users (local Keycloak only, password `demo`):

| User | Tenants (Keycloak organizations) |
|---|---|
| `alice` | `bakery-a`, `bakery-b`: switch between them without logging in again |
| `bob` | `bakery-a` |

On Linux, if the services cannot reach Keycloak over TLS, trust the dev certificate for OpenSSL:
`dotnet dev-certs https --trust` and `export SSL_CERT_DIR="$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs"`.

Tracing: Platform spans carry `onebiz.tenant_id` and `onebiz.tenant_slug`, Gateway and Medusa spans carry `onebiz.tenant_slug`.
See a store event's trace with `aspire otel traces platform --search <order id>` or on the dashboard's Traces page.

```bash
dotnet test     # integration tests start PostgreSQL in Docker (Testcontainers)
```

Schema changes: `dotnet tool restore`, then
`dotnet ef migrations add <Name> --project src/OneBiz.Platform.Data --output-dir Migrations`.

### Shell (React)

The gateway serves the shell's production build on the app origin, `https://localhost:7008`, next to the BFF. The AppHost
runs `npm install` and then `vite build --watch` in `web/shell` and passes the output directory (`web/shell/dist`) to the
gateway as `Shell__Root`; reload the page after an edit. The gateway creates the directory if it is missing and answers
`503` ("Shell is not built yet.") for pages until the first build finishes. Without `Shell:Root` the gateway serves no shell.

- **Headers and caching.** Every shell response (HTML and assets) carries a strict Content-Security-Policy
  (`script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'` and so on, no inline scripts or styles),
  `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin` and `X-Frame-Options: DENY`. `index.html` is `no-cache`;
  the fingerprinted files under `/assets/` are `immutable` for a year. Proxied responses (Medusa admin, store, platform API)
  and BFF endpoints do not get these headers.
- **Client routes.** A browser navigation (`Accept: text/html`, GET or HEAD) to a path without a file extension that is not
  `/api`, `/bff`, `/apps`, `/sites`, `/signin-oidc`, `/signout-callback-oidc`, `/health`, `/alive` or `/assets` gets
  `index.html`. Everything else keeps its normal 404, 401 or 403, and unknown files are never answered with the index.
- **Session.** The shell calls only `/bff` and `/api` with `fetch` (same origin, `X-CSRF: 1`). `GET /bff/user` at start shows
  the user, the current tenant and the "Sign out" link; a 401 there means "not signed in" and shows a "Sign in" link (no
  automatic redirect on the first visit). A 401 from any later call means the server session expired: the shell navigates to
  `/bff/login?returnUrl=...` once, and Keycloak's SSO session usually completes the login without a prompt. If the
  previous attempt was less than 30 seconds ago (`sessionStorage` key `onebiz.relogin`), it stops and shows "Your session has
  ended. Sign in again." instead of looping.
- **Plan limits.** A `403` problem of type `https://onebiz.dev/problems/module-not-in-plan` becomes a `ModuleNotInPlanError`
  (`module`, `currentPlan`, `upgradeTo`, `upgradeUrl`) for the upgrade prompts of the next steps.
- **Top bar and modules.** Once signed in with a tenant, the shell loads `GET /api/platform/tenant` and `/api/platform/plans`.
  The bar shows the tenant name and its plan badge; the app switcher (Dashboard, Customers, Commerce, Website, Reports,
  Billing) links to client routes (`/crm`, `/website`, ...) handled in the shell without a router package. A module the
  plan lacks stays linked and carries a badge with the cheapest plan that has it ("Available on Growth"); its page offers
  "Upgrade to Growth" (`POST /api/platform/subscription`, tenant admins only) and opens at once on success.
- **Tenant switcher.** A user of several tenants (Keycloak organizations) gets a "Tenant" select in the top bar. A choice posts
  `POST /bff/tenant`, then reloads `/bff/user`; the shell shows the tenant that reload returned, remounts the pages and
  leaves a customer profile for the customers list. Every `/api/` call carries the slug it was started for
  (`X-OneBiz-Tenant`); a `409` tenant-mismatch (another tab switched) reloads the session once, however many calls were
  refused, and shows "The tenant was switched in another tab. You are now working in {slug}." Nothing is retried, and an
  answer started for one tenant is never stored once the session shows another. The switcher and plan changes exclude each other while pending.
- **Order link from the owner email.** `/open/{slug}/orders/{orderId}` (validated: slug as on the platform, order id
  `[A-Za-z0-9_-]{1,64}`) opens the order in the commerce admin. In the order's tenant it opens at once; in another tenant of
  the user it asks first ("Switch to {slug} and open the order"), switches only after the click and navigates only if the
  reloaded session shows that tenant; for a tenant the user does not belong to it offers "Sign in again". An anonymous
  visitor signs in and comes back to the same path. The target is `/apps/commerce/app/orders/{id}?onebiz-tenant={slug}`
  (see "Commerce admin"); the automatic open replaces the `/open/...` entry in the history, so Back does not open the admin again.
- **Admin entries.** The Commerce page offers tenant admins "Open the store admin", "Orders" and "Products"
  (`/apps/commerce/app/{,orders,products}?onebiz-tenant={slug}`, the slug of the tenant the page shows, in a new tab); other
  users see "Only a tenant admin can open the store admin." and no link. The Website page offers "Open the site" to everybody
  and "Open the site admin" to tenant admins, in new tabs, from the `website` field of `GET /api/platform/tenant`
  (`{ "url", "adminUrl" }`, absolute `https:` URLs only; anything else, or `null`, shows "The site is not set up yet."). Whether
  the user is a tenant admin comes from `isTenantAdmin` of `GET /bff/user` (the realm role of the server-side access token):
  **a hint for which links to show only**. The gateway, the Medusa proxy and the site sign-in still decide access (a member
  who types the URL gets `403`). Both admins are top-level navigations, never frames: the Medusa admin shares the shell's
  origin and session, and the Orchard admin lives on another site (`dev.localhost` against `localhost`) whose `Lax` and
  `Strict` cookies and Keycloak sign-in do not work in a cross-site frame.
- **Pages.** An open module shows its page: the dashboard (plan, customers, commission and sales cards, each loading on its
  own; the sales card is a teaser with a link to Reports on a plan without `reports`), Customers (`/crm`: segment filter,
  25 per page) with the customer profile (`/crm/{id}`), Reports and Billing (a month picker, empty means the current UTC
  month). They read `/api/platform/crm|billing|reports/...` through `apiFetch`; the platform allows these routes to tenant
  admins only, so a member sees "Only a tenant admin can see ...". Only the latest request of a page writes (older ones are
  aborted and dropped), a page refetches only when its own parameters, the tenant slug or the plan code change, and a
  module-not-in-plan answer locks the module once, without a retry loop. Commerce and Website show the admin entries above.

To work on the layout without the AppHost and the BFF (`npm run dev` has no backend, so the session stays anonymous):

```bash
cd web/shell
npm ci          # install exact versions from package-lock.json
npm test        # Vitest
npm run build   # type check and production build into dist/
npm run dev     # Vite dev server, no BFF
```

### How a request is authenticated

1. The browser talks only to the gateway. It holds one `__Host-onebiz` cookie with a random session id.
2. Login is OIDC Authorization Code + PKCE (and PAR) against Keycloak. Tokens never reach the browser:
   the session (claims, tokens) is stored in Redis, encrypted with ASP.NET Core Data Protection. The selected tenant is
   stored apart from the ticket (`onebiz:session-tenant:{id}`, keyed by a random id fixed at login), so a request that
   renews its old copy of the ticket can never undo a tenant switch, and a switch (`POST /bff/tenant`) never rewrites
   the tokens.
3. Close to expiry the gateway refreshes the access token with the refresh token on the next request.
   If the refreshed token no longer lists the selected tenant, the gateway clears the selection.
4. `/api/platform/**` is proxied by YARP. The gateway drops the browser's `Cookie`, `Authorization` and
   `X-Tenant-Id`, then adds `Authorization: Bearer <access token>` and `X-Tenant-Id: <selected tenant>`.
5. The platform validates the JWT (issuer, audience `onebiz-platform`, signature) and accepts `X-Tenant-Id`
   only if the tenant is in the token's `organization` claim. Otherwise `403`.
6. Cookie-authenticated calls must send `X-CSRF: 1`; logout requires the session id (`sid`).
   The session cookie is shared by every tab, so the shell also sends `X-OneBiz-Tenant: <slug>` on every `/api/` call: when it
   differs from the session's selected tenant (another tab switched), the gateway answers `409`
   (`https://onebiz.dev/problems/tenant-mismatch`, with `expectedTenant` and `currentTenant`) before any plan lookup,
   rate-limit permit or proxying. Calls without the header (curl, scripts, signup) are unchanged; the header never reaches
   the upstream services.
7. Inside the platform the tenant reaches PostgreSQL: an EF Core interceptor sets `app.tenant_id` on every
   connection, row-level security policies filter tenant-owned tables, and the API connects as `onebiz_app`,
   a role that is neither the table owner nor a superuser and has no DDL rights. EF Core query filters are a
   second line of defence. `tests/OneBiz.IsolationTests` proves it; drop the policy and they fail.
8. When the Keycloak session ends anywhere (logout in another app, admin action), Keycloak calls
   `POST /bff/backchannel-logout` with a signed logout token and the gateway deletes the matching session.

### Signup

Any logged-in user can create a business with Platform `POST /api/tenants` and `{ "slug": "bakery-c", "name": "Bakery C" }`
(through the BFF: `POST /api/platform/tenants`, with `X-CSRF: 1`). The slug becomes the Keycloak organization alias:
3–40 lowercase letters, digits and single hyphens, not a reserved name. The platform first creates the organization
and adds the caller as a member through the Admin REST API (service account of the confidential client
`onebiz-provisioner`). Then one transaction stores the tenant, its `free` subscription and `tenant.created` in the
outbox. If a later step fails, the platform deletes the organization again: an organization without a tenant row
is harmless, a tenant without an organization could not be used. A taken slug returns `409`. Organization create
is never retried automatically, so a lost response cannot turn into a false `409`.
`onebiz_app` still cannot insert tenants: it may only execute the `SECURITY DEFINER` function `provision_tenant`,
which validates its arguments and sets `app.tenant_id` only for its own subscription insert. `tenant.created` waits
in the durable queue `provisioning.tenants` for a future provisioning worker (stores are static for now, see Commerce). The current token does not list
the new organization yet: the shell re-logs in silently (`GET /bff/login`, no prompt while the Keycloak session
lives) and then selects the tenant.
The service account has `manage-realm` (create and delete organizations) and `manage-users` (add members), which
is broader than needed. Organization-scoped admin roles in Keycloak 26.7+ require fine-grained admin permissions;
narrowing it is a production follow-up. Since Keycloak 26.8.2 the Admin REST API also rejects tokens without the
`kc-admin-api` client scope (401), so the client lists it among its default scopes.

### Commerce

Each tenant has its own Medusa store: a container built from `apps/medusa` and its own database (silo model).
`bakery-a` and `bakery-b` are defined in the AppHost; the container migrates and seeds itself on start (admin user,
EUR region, courier shipping, three products, a publishable key titled `OneBiz storefront`). The migration service
then logs in to each store's admin API, reads that key and records the store in `commerce_stores`
(URL + key, forced RLS, read-only for `onebiz_app`). `GET /api/tenant` returns it as `commerce`.

The gateway forwards `/apps/commerce/store/**` to `/store/**` of the selected tenant's store, resolved by service
discovery. It injects the tenant's publishable key and drops what the browser sent in `Cookie`, `Authorization`,
`X-Tenant-Id` and `x-publishable-api-key`, as well as any `Set-Cookie` from the store. The calls need `X-CSRF: 1`
like other API calls. A tenant without a store (for example one created by signup) gets `404`; provisioning stores
for new tenants is not implemented yet.

### Commerce admin (single sign-on)

A tenant admin opens `/apps/commerce/app/` on the gateway and lands in the Medusa admin of the selected tenant's
store without a second login ([ADR-009](docs/adr/0009-single-sign-on-into-the-commerce-admin.md)). The gateway decides
who enters: a session, membership in the selected tenant, the `tenant-admin` realm role and the `commerce` entitlement;
everyone else gets `403`. It then asks the store's server-to-server endpoint `POST /onebiz/sso/token` (guarded by a
per-store shared secret) for a 15-minute Medusa admin token. The store finds or creates the Medusa user just in time.
The gateway caches the token in memory for up to ten minutes and adds it as `Authorization: Bearer` to
`/apps/commerce/admin/**` → `/admin/**`. The token never reaches the browser, so ending the OneBiz session ends admin
access. The SPA cannot send `X-CSRF`, so unsafe admin calls need a same-origin `Origin` (or
`Sec-Fetch-Site: same-origin`) instead. The SPA's `DELETE /apps/commerce/auth/session` returns `204`; other Medusa
`/auth` calls are not proxied. The admin build bakes the gateway URL (`https://localhost:7008/apps/commerce`).
Each loaded dashboard is bound to its tenant (`X-OneBiz-Admin-Tenant`, set by a script the gateway adds to the HTML):
after switching tenants, an older tab gets `409` until reloaded.
The shell opens the admin with `?onebiz-tenant={slug}`, the tenant it showed when the user clicked. For a `GET` or `HEAD`
of `/apps/commerce/app/**` the gateway compares it, before the plan and role answers, with the session's selected tenant
(the same snapshot that picks the store and the injected tenant): a mismatch or a missing selection is a `409` HTML page
("Store admin opened for another tenant", no script, with a link to the admin of the current tenant), a repeated, empty or
malformed value (the platform's slug rule) a `400` page, and nothing reaches the store or the token exchange. On a match the
parameter is removed from the upstream query; anonymous visitors get the usual login redirect with the parameter kept in the
return URL. Without the parameter a request binds to the session's selected tenant as before (curl, bookmarks), except that in a browser tab whose admin was opened for another tenant the injected script relaunches the page with the remembered tenant, which leads to the `409` page (it links to the admin of the current tenant). The injected script remembers the tenant of the tab in
`sessionStorage` (`onebiz.admin-tenant`), removes the parameter from the address bar, and on a later document of the same
tab that is bound to another tenant (a reload after a switch in another tab) relaunches itself with the remembered tenant,
so the gateway shows the `409` page instead of silently opening the other store. Admin HTML (the dashboard documents and
these pages) carries `X-Frame-Options: DENY` and an extra `Content-Security-Policy: frame-ancestors 'none'` next to the
store's own policy; assets and API answers are unchanged. Creating API keys and invites, and resetting passwords or changing auth providers of users, in the Medusa admin is
refused (`403`), because they would outlive the OneBiz session. Product images uploaded in the admin are served through
`/apps/commerce/static/**` (sandboxed by CSP and `nosniff`, non-raster files as downloads) and kept in a per-store volume.

### Website (Orchard Core)

Tenant websites run on a single Orchard Core host (`src/OneBiz.Website`) backed by one PostgreSQL database (`website`)
using the Bridge model: one Orchard tenant with its own table prefix per platform tenant. The `Default` tenant is
host-only (auto-set up with the `SaaS` recipe, prefix `host`, admin `host-admin` and an Aspire secret password) and stays
internal; unmatched hosts and prefixes return `404` instead of falling back to it. Each site tenant is bound to the host
`{slug}.{OneBiz:Sites:Domain}` (default `dev.localhost`, validated as DNS labels) with an empty prefix, and keeps its slug
in the shell setting `OneBizSlug`. A shell created earlier with the slug as prefix is moved to its host by the next
provisioning `PUT` (shell reloaded, data untouched); until then the website host answers `404` for it, because a shell
reachable only by its prefix would share one browser origin with other such shells.

Every tenant site has its **own browser origin** `https://{slug}.dev.localhost:7010/` (gateway `sites` HTTPS endpoint,
`Website:PublicOrigin` gives scheme and port, `Website:SitesDomain` the domain, default `dev.localhost`; the .NET dev
certificate covers `*.dev.localhost` and `*.localhost` resolves to loopback, so no hosts file is needed). Tenant-controlled
HTML and scripts must be neither same-origin with the BFF (`https://localhost:7008`, whose `/api/**` and `/bff/**` they
could call with `X-CSRF: 1`) nor with another site: an Administrator can disable the HTML sanitizer, and path-scoped
cookies on one shared origin would not stop a script of site A from reading the admin pages of site B that a visitor is
signed in to. Cookies of a site are host-only. In production the sites domain becomes a registrable domain of its own
(and later custom domains).

On the sites listener (selected by port), the gateway picks the site by `Host`: `{slug}.{SitesDomain}` with a valid,
non-reserved slug and the configured port. It forwards the request path unchanged to the website host with
`X-Forwarded-Host` (that host, lowercase) and `X-Forwarded-Proto` (dropping `X-Forwarded-Prefix`), bypasses BFF CSRF,
session authentication and tenant-plan lookups, and still strips the gateway session cookie, `Authorization`,
`X-Tenant-Id` and `X-CSRF` upstream. The sites rate limits apply to forwarded site traffic only. On a site host
`/host/**`, `/health`, `/alive` and `/bff/**` return `404` locally; a name below the sites domain that is no site
(`host.dev.localhost`, `a.b.dev.localhost`) returns `404`, a foreign `Host` or the wrong port `400`. The bare
`https://localhost:7010/` is a `404` landing, except that old links `https://localhost:7010/{slug}/{rest}` get a `302` to
`https://{slug}.dev.localhost:7010/{rest}` (query kept). On the app origin (`https://localhost:7008`) nothing is proxied
to the website: `/sites/{slug}/...` redirects (`302`) to the site's origin (an invalid slug is `404`), `/sites`, `/sites/`
and `/sites/host/**` stay `404`, and `/apps/storefront/**` on Growth or above redirects (`302`) to
`https://{selected-tenant}.dev.localhost:7010/admin`.

**Site provisioning:** The platform is the source of truth for which tenants have a website and pushes desired state to
the website host's `OneBiz.Website.Provisioning` module (enabled only on the `Default` tenant) via idempotent
`PUT /host/api/onebiz/sites/{slug}` (`name`, required `enabled`, and optional `commerce` store URL and publishable key;
inspected with `GET /host/api/onebiz/sites/{slug}`). Calls authenticate with a dedicated Keycloak service-account client
(`onebiz-site-provisioner`, audience `onebiz-website`, `azp` verified) separate from `onebiz-provisioner`, failing closed
when the authority is unconfigured. Each site tenant uses shell name `slug.Replace('-', '_')`, a random setup `Secret`,
a random table prefix (`t_` plus 10 random lowercase hex characters stored in shell settings, within PostgreSQL's 63-byte
identifier limit), and the vetted `OneBizStorefront` setup recipe. Retrying setup for an uninitialized shell allocates a
fresh prefix first (logging the abandoned prefix at warning level for operator cleanup) and regenerates once if Orchard
reports a prefix collision. Non-`Default` shells that are not `Running` (uninitialized, initializing, or disabled), or not matched by one of their own
hosts, are never publicly routable and return `404`. Downgrading a tenant off the `website` module transitions its Orchard tenant
to `Disabled` so public requests return `404` while keeping its database tables and content intact for re-enabling.
Platform consumes `tenant.*` and `subscription.*` from the durable RabbitMQ queue `platform.websites` as triggers,
serializes reconciliation per tenant from the PostgreSQL read through the outbound PUT with a session-level PostgreSQL
advisory lock, and re-reads current state under RLS; a startup resync (`Website:Provisioner:ResyncOnStartup`) reconciles
every tenant once on boot (retrying with backoff on transient startup failures, and each tenant that fails transiently up to
`Website:Provisioner:ResyncTenantAttempts` times, default 4, starting at `ResyncTenantRetryDelay`, default 5 seconds, doubling) so seeded tenants get their sites and
missed events self-heal.

**Site links and framing:** `GET /api/platform/tenant` (and the plan-change answer) carry `website`:
`{ "url": "https://{slug}.dev.localhost:7010/", "adminUrl": "https://{slug}.dev.localhost:7010/admin" }` when the active plan
has the `website` module, else `null`. This is the desired state computed from the configured site origin
(`Website:SitesOrigin`); whether the site is already provisioned and running is not checked, so a link may briefly answer
`404` after an upgrade. On the sites listener the gateway adds `X-Frame-Options: DENY` and an extra
`Content-Security-Policy: frame-ancestors 'none'` to every response (redirects, errors and its own `429` included) of the
site admin (`/admin/**`) and of the sign-in and sign-out paths (`/signin-oidc`, `/signout-callback-oidc`, Orchard's `/Login`
and its related external-login, two-factor, recovery, `LogOff` and `AccessDenied` routes, Orchard's account pages under `/Users/**` such as `/Users/LogOff`, and the error pages under `/Error/**` such as `/Error/403`), whatever the site sent; storefront
pages keep their headers.

**Site admin sign-in:** Opening `https://{slug}.dev.localhost:7010/admin` signs a tenant admin into that site's Orchard Core
admin via Keycloak single sign-on (`OneBiz.Website.Sso`, enabled only on site tenants and never on the `Default` tenant,
configured from `OneBiz:SiteSso:*` process configuration rather than the Orchard database; missing configuration registers
no scheme and fails closed while keeping public pages up). The confidential Keycloak client `onebiz-sites` uses
Authorization Code + PKCE (`S256`); its redirect URI is `https://{slug}.dev.localhost:7010/signin-oidc` (callback paths sit
at the site root). Keycloak allows a wildcard only at the end of a path, so the realm file lists no site URI: the platform
registers the exact URIs of every site it reconciles to running (see below). On callback, the module inspects the back-channel access token and ID token and admits only users who belong
to the Keycloak organization whose alias matches the site slug (ordinal comparison), hold the `tenant-admin` realm role,
and have a verified e-mail; failing this access rule returns `403` and creates no Orchard user, whereas protocol and remote
sign-in failures (such as a missing/unreadable access token, missing/invalid correlation cookie, or cancelled Keycloak login)
return `400` with a retry link back to `/admin`. Allowed users are created just in time with the `Administrator` role
on that site only. Each site admin cookie is non-persistent and non-sliding and records the Keycloak sign-in timestamp
(`onebiz_sso_at`) with an absolute deadline (`OneBiz:SiteSso:SessionLifetime`, default 30 minutes, validated `> 0`) enforced
on every validation: unstamped or expired cookies are rejected and signed out, and local cookie re-issues preserve the
original timestamp and deadline so expired sessions always return through Keycloak and re-evaluate the access rule. Local
password sign-in is blocked in code on site tenants regardless of Orchard's
`DisableLocalLogin` site setting (which remains enabled as a UI hint; the random-password `site-admin` account created at
setup cannot sign in while SSO is enabled).
The OIDC correlation and nonce cookies are renamed to `onebiz-site-corr.` and `onebiz-site-nonce.` (`Secure`, `HttpOnly`,
`SameSite=None`, path `/signin-oidc`) and the admin session cookie has path `/`, all host-only; the names are distinct because the gateway's sites pipeline strips `.AspNetCore.Correlation.*`,
`.AspNetCore.OpenIdConnect.Nonce.*` and `.AspNetCore.Antiforgery.*` in both directions to isolate the BFF login flow.
Demo users `alice` and `bob` in `infra/keycloak/onebiz-realm.json` have fixed UUIDs so re-importing the realm on Keycloak
restart preserves their `sub` claim and existing Orchard external login links.

**Site redirect URIs in Keycloak:** Before the platform pushes a running site (`PUT`), the reconciler adds
`https://{slug}.dev.localhost:7010/signin-oidc` to `redirectUris` and the exact `.../signout-callback-oidc` to the
`post.logout.redirect.uris` attribute of the `onebiz-sites` client (an exact URI instead of a wildcard over the site origin,
where tenant scripts may run; the attribute's default `+` is replaced by the explicit list). It uses the Keycloak admin REST
API as the `onebiz-provisioner` service account (realm role `manage-clients` in the realm file, token as for organizations):
`GET /admin/realms/onebiz/clients?clientId=onebiz-sites`, then `PUT /admin/realms/onebiz/clients/{id}` with the whole
representation (without `secret`) only if a URI is missing. The read-modify-write runs under a PostgreSQL advisory lock
(taken after the tenant's reconcile lock, on the same connection), so reconciles of different sites cannot overwrite each
other. URIs are never removed, so a disabled site keeps them. Keycloak re-imports the realm on every stand start and the
client comes back without site URIs; the startup resync reconciles every tenant and registers all running sites again. The dev
stand re-imports the realm on every Keycloak start and the platform re-registers only on its own start, so restarting
Keycloak alone leaves the sites without redirect URIs until the platform restarts or the site is reconciled again. A
Keycloak failure fails the reconcile before the website `PUT`: 5xx and network errors retry like the website calls, 4xx go to
the error queue.

Configuration (the AppHost sets all of them from one domain and port constant): gateway `Website:PublicOrigin`,
`Website:ListenerPort`, `Website:SitesDomain`; website `OneBiz:Sites:Domain`; platform `Website:SitesOrigin` (required origin
template with `{slug}`, e.g. `https://{slug}.dev.localhost:7010`) and `Website:SitesClientId` (default `onebiz-sites`).

**Storefront:** The `OneBiz.Website.Storefront` module (enabled by the `OneBizStorefront` recipe and on every `PUT` for a
running site, so older sites get it too; never on the `Default` tenant) shows the products of the site's own Medusa store.
The store URL and publishable key come from the site's commerce settings written by provisioning; the URL is the
service-discovery name `http://medusa-<tenant>`, which the AppHost makes resolvable for the website. Data is read
server-side from the Medusa Store API (`/store/regions`, `/store/products`, header `x-publishable-api-key`), never in the
browser, and prices come from the first region as `6.00 EUR`. The **Product grid** widget (content type `ProductGrid`,
`Heading` up to 100 characters, `Limit` 1 to 50, default 12) can be placed in any page's FlowPart; new sites get one on the
home page. Product pages are served at `/products/{handle}` on the site's own origin in the site theme (handle `^[a-z0-9]+(-[a-z0-9]+)*$`,
at most 100 characters, otherwise `404` without calling the store; unknown product or site without commerce settings
`404`; store down `503`). Store data is HTML-encoded and only absolute `http(s)` thumbnails are used. A missing or broken
store never breaks a page: the widget shows "This store is not connected yet." or "Products are temporarily unavailable.".
Successful results are cached in memory per tenant, store URL and key hash for `OneBiz:Storefront:CacheDuration` (default
60 seconds, a `TimeSpan` such as `00:01:00`, at most 1 day); failures are not cached, and changed commerce settings use new cache entries. Each store call is bounded by
`OneBiz:Storefront:RequestTimeout` (default 5 seconds, a `TimeSpan` such as `00:00:05`, from 1 second to 5 minutes; values
outside the range fall back to the default); a successful response body is read inside each attempt, so a stalled body is
retried too; `TransientRetryHandler` retries a GET twice (after 100 and 300 ms,
2 seconds per attempt) on network errors, 408, 429 and 5xx. The host's standard resilience handler is not applied inside
tenant containers (its pipeline registry belongs to the host), only service discovery is.

**Shop on the site:** The same module serves a complete shop without JavaScript (forms and POST-redirect-GET; one small
optional script only submits the sort form). Pages: `/products` (all products, `?category=<handle>` from the products' categories,
unknown category `404`, `?sort=price-asc|price-desc|name`; the store is read once with up to 50 products), product pages with a variant
select, quantity and "You may also like", `/cart`, `/checkout` and `/checkout/confirmation`. Cart and checkout talk to the store
through `MedusaCartClient`, a typed client of its own whose writes are never retried (only GETs are, by `TransientRetryHandler`).
The cart lives in the store, never in `IMemoryCache`; the browser holds three HttpOnly, Secure, SameSite=Lax cookies with the `__Host-` prefix (Path=/, no Domain, so a sibling site
of the same parent domain cannot plant them): `__Host-onebiz-shop-cart` (the cart id protected with the site's own data protector,
30 days), `__Host-onebiz-shop-count` (digits, display only, so the header counter needs no store call) and `__Host-onebiz-shop-order`
(the order id, time-limited protector, 1 hour, read only by the confirmation page; no order id appears in any URL). The gateway strips only its own session
cookie (`__Host-onebiz`, `__Host-onebizC<digits>`) and the correlation, nonce and antiforgery cookies, so these names pass. A cookie that cannot be unprotected, does not hold a cart id, or belongs to another site is
treated as no cart; a cart that is gone clears the cookies. A cart that is already completed (the answer of `complete` was lost)
is recovered: `/cart`, adding an item or changing a quantity completes it again, sets the order cookie, clears the cart cookies and
goes to `/checkout/confirmation` (the item is not added); while the store cannot answer, the page is `503` and the cart cookie stays. Every POST (`/cart/items`, `/cart/items/{id}`,
`/cart/items/{id}/remove`, `/checkout`) validates the antiforgery token (Orchard's own cookie, named `__orchantiforgery_<hash>`,
so the gateway does not strip it), ids used in store URLs are matched against a pattern, quantity is 1 to 99, and a bad request is
a message from a fixed list (`?m=<code>`), never raw store text and never a `500`. Store down: `503` page, cart cookie kept.
Checkout is one page (contact, delivery address with the region's countries, delivery option with prices, payment, order summary).
The POST runs update cart, list shipping options again (the chosen one must be among those listed for the saved address), set the
shipping method, compare the total the visitor saw with the store's total (`409` and "The total has changed" on a difference; the
total shown is the cart's own whenever the chosen option is already the cart's shipping method, so shipping tax and promotions are
included, and only another option is estimated from its list price),
payment collection (reused when it exists) and session, then `complete`. An address for which no delivery option is listed can be submitted without one: it is saved, the options are listed
again and the delivery section says so (changing the country recovers). A failed step redisplays the form with a generic message
and charges nothing, except `complete` with an unknown outcome ("We could not confirm your order yet. Please do not order again"); insufficient stock goes to the
cart with the stock message and the cart cookie stays. `complete` has its own budget, `OneBiz:Storefront:CompleteTimeout` (default
20 seconds, a `TimeSpan`, from 1 second to 5 minutes; values outside the range fall back to the default); the cart client has no
overall timeout and bounds every call itself (`RequestTimeout`, or `CompleteTimeout` for `complete`); the cart cookie stays until the order exists, and completing a completed cart returns the same order, so a retry
or a double submit ends on one order. `pp_system_default` is labelled "Pay on delivery" (no card data is asked). Pages with cart or
order data send `Cache-Control: no-store`.

**Shop theme and landing page:** `OneBiz.Website.ShopTheme` (an Orchard theme, no base theme; new sites get it from the recipe,
existing sites keep their theme) draws a top strip, a sticky header (brand, Shop, categories, Our story, cart counter), the content and a
footer, with local CSS and system fonts only, skip link, focus styles, `aria-live` messages and `prefers-reduced-motion`. The
**Shop** group of the site settings (Configuration, Settings, Shop; permission to manage settings) holds `ShopSettings`: brand name
(falls back to the site name), tagline, about, email, phone, address, opening hours (lines separated by ` / `), announcement and colour palette (`terracotta`, the default, or `plum`; a fixed list, any
other stored value renders as the default; the layout writes the name into `data-palette` on `<html>` and `shop.css` has a block per
palette);
empty blocks are not drawn. The landing page is made of widgets the owner can edit: `ShopHero`, `ShopHighlights` (`Title | Text`
lines, at most four), `ShopCategories` (tiles with the first product's photo), `ShopStory` (anchor `#story`) and `ShopCallout`,
plus the `ProductGrid` widget, which has an optional `Category` handle. Editor URLs must be site-relative (`/x`, not `//x`), a plain
`#anchor` or absolute http(s); everything is HTML-encoded. The storefront views also render under `TheTheme`. Unknown addresses get
a styled error page.

**Demo shop:** `OneBiz:DemoShop:Sites` maps a site slug to the name of a demo content set (empty by default), for example
`OneBiz:DemoShop:Sites:bakery-a=golden-crust`. The names are `golden-crust` ("Golden Crust" bakery, terracotta palette, landing content
item id `4onebizdemoshoplanding0001`) and `plum-praline` ("Plum & Praline" patisserie, plum palette, landing content item id
`4onebizdemoshoplanding0002`). On a `PUT` for a listed slug, after the storefront feature is ensured, that content (shop settings, a landing
page, home route and the shop theme) is written exactly once: the marker `OneBizDemoShopSettings.Applied` is stored in the site settings as
the last step, so owner edits are never overwritten. A failed attempt, including an unknown name, is logged as a warning, never fails the
`PUT`, writes no marker and is retried by the next `PUT`. The old home page stays as a normal page. The AppHost keeps one table
(tenant, store name, demo shop name) that sets both this mapping and, for the store, `ONEBIZ_DEMO_SHOP` (bakery-a `golden-crust`,
bakery-b `plum-praline`; see `apps/medusa/README.md`). The photos are in `src/OneBiz.Website.ShopTheme/wwwroot/demo/` (`golden-crust`) and
`.../demo/plum-praline/`, served at `/OneBiz.Website.ShopTheme/demo/...`; their licenses and sources are in
`src/OneBiz.Website.ShopTheme/CREDITS.md`.

### Plans and module access

The gateway checks named authorization policies on `/apps/{module}/**` placeholder routes.
`storefront` requires the `website` entitlement. The current access token must list the selected tenant,
otherwise the gateway returns a plain `403` problem. A module outside the current plan returns
`403 application/problem+json` with the current plan, the first eligible upgrade and its API URL.
If the plan catalog is unavailable, the response has `upgradeTo: null`. An unavailable tenant entitlement
lookup returns `503`.

Tenant admins can call Platform `POST /api/subscription` with `{ "planCode": "growth" }`
(through the BFF: `POST /api/platform/subscription`, with `X-CSRF: 1`). Changes preserve subscription
history in one transaction; concurrent changes return `409`. In the demo realm, only `alice` has
the `tenant-admin` role, shared across her organizations for this POC.

HybridCache keeps entitlements in Redis for five minutes and locally for 30 seconds; the plan catalog
is cached for ten minutes. Override these defaults in `Entitlements` (`Expiration`, `LocalExpiration`,
`PlanExpiration`). Successful proxied plan changes advance the shared cache generation for the selected
tenant. Subsequent lookups on any gateway use the new generation. Subscription events also advance it
when a plan changes directly on Platform.

### Events

Integration events use plain JSON with `event_id` (UUID v7), `tenant_id`, `type`, `occurred_at` (ISO 8601),
and `payload`. RabbitMQ routes them through the durable topic exchange `onebiz.events` with the event type
as both the routing key and AMQP type. Platform saves `subscription.changed` in the PostgreSQL outbox in
the same transaction as the plan change. Wolverine delivers it after commit. Gateway instances compete
for messages on `gateway.entitlements`, bound to `subscription.*`, and invalidate the shared Redis cache.

Medusa stores publish `commerce.order.placed`, `commerce.customer.created`, and `commerce.payment.captured`
as plain JSON to `onebiz.events` with `tenant_slug`, decimal strings, and a deterministic UUID v5 `event_id`.
Platform consumes `commerce.#` from `platform.commerce`, resolves `tenant_slug` to `tenant_id`, and writes
an `inbox_events` deduplication row in the same database transaction as the `commerce_orders` and
`commerce_customers` read models (all protected by forced RLS). Tenant admins read them via
`GET /api/commerce/orders` and `GET /api/commerce/customers` (or `/api/platform/commerce/**` through the BFF).

Each new `commerce.payment.captured` event also appends an entry to `commission_entries` in the same
transaction, rated at the tenant's subscription plan in effect at `captured_at` (`onebiz_app` cannot
`UPDATE` or `DELETE` ledger rows, and forced RLS isolates tenants). Tenant admins read monthly summaries
via `GET /api/billing/statement?period=YYYY-MM` (or `/api/platform/billing/statement` through the BFF),
which returns the active subscription, per-currency totals, and the latest 50 entries for the period.

Customer 360 is computed directly from `commerce_customers` and `commerce_orders` at query time, with no
separate projection or table. Tenant admins query `GET /api/crm/customers` (with optional `segment`, `limit`,
and `offset`) and `GET /api/crm/customers/{customerId}` (or `/api/platform/crm/**` through the BFF) for
per-currency captured lifetime value, order timelines, and database-evaluated segments: `vip` once a customer
reaches `VipMinOrders` placed orders or `VipMinLifetimeValue` captured in any single currency, `repeat` at
`RepeatMinOrders` placed orders, and `new` otherwise (configured under `Crm:Segments`, defaults 2 / 5 / 500).
Orders without a customer id are not attributed to any profile and do not count toward lifetime value.

Inserting a new order from `commerce.order.placed` also writes an `OrderPlacedNotification` message to the
PostgreSQL outbox in the same projection transaction, routed to Wolverine's durable local queue
`order-notifications`. Its handler loads the owner address from `tenant_notification_settings` (a tenant-owned table with forced RLS,
written at signup from the verified `email` claim or seeded in dev, avoiding Keycloak calls on the hot path) and the order under RLS,
then sends a plain-text email over SMTP to MailPit with MailKit (`Notifications:From` and `Notifications:AppBaseUrl`).
SMTP failures retry with cooldown before moving to the error queue; delivery is at-least-once, and a deterministic
`Message-Id` (`<order-{orderId}.{tenantSlug}@onebiz.test>`) lets mail clients collapse duplicates. The mail's order link is
`{Notifications:AppBaseUrl}/open/{tenantSlug}/orders/{orderId}`, a shell route that switches to the order's tenant after a
membership check and a click (see "Shell (React)").

The owner dashboard reads `GET /api/reports/summary?period=YYYY-MM` (tenant admins; `/api/platform/reports/summary` through the BFF),
a Pro-plan module (`reports`) enforced at the gateway with the same upgrade response as other gated modules. For one UTC calendar month
(default: current) it returns per-currency orders placed and order value (by `placed_at`), revenue, commission and net revenue
(by capture time, from the commission ledger), a per-day series, and the top 5 customers by revenue per currency. Currencies are never
summed together, and all queries run in one read-only `REPEATABLE READ` transaction, so the figures reconcile.

### Rate limits

`/api/platform/**` and `/apps/**` (except the static admin SPA under `/apps/commerce/app/**`) share per-tenant token buckets: Free 60, Growth 300, Pro 1200,
Business 3000 and Enterprise 10000 requests per minute. Callers without current membership in the selected
tenant get 30 per user or IP. Tenant sites have per-IP budgets of their own: 600 reads per minute (`RateLimits:Sites`; one shop
page is a document plus its styles and photos) and 30 for every other method (`RateLimits:Anonymous`: cart, checkout, sign-in
forms). Configure these values in `RateLimits` (for example, `RateLimits:Free`).
Unknown or unavailable plans use Free. After a failed plan lookup, `RateLimits:FailureCooldown` (default
`00:00:05`) controls how long each gateway uses Free before retrying plan resolution for that tenant.
Module authorization can still check entitlements during the cooldown.
`POST /api/platform/subscription` has a separate bucket of five requests per minute per user (per IP
without a user ID), configurable with `RateLimits:Billing`. Upgrades stay reachable when the tenant
bucket is exhausted.

Tenant buckets hold one minute's budget and refill proportionally to elapsed time at a rate of one sixth of the
budget per 10 seconds (rounded down, at least one token per 10 seconds). Free recovers about one token
per second. Once the gateway sees a plan change, it switches the tenant to that plan's bucket at once.
Rejections return `429` with a problem body and `Retry-After` from the limiter lease, or an estimate of
the time to refill one token if the lease omits it. BFF, health and static files are excluded.
Limits are in memory per gateway instance: N instances allow up to N times the budget. Production needs
a Redis-backed distributed limiter or limiting at the edge.

## Repository layout

```
src/
  OneBiz.AppHost/          Aspire orchestration
  OneBiz.ServiceDefaults/  OpenTelemetry, health checks, resilience
  OneBiz.Platform/         control plane API
  OneBiz.Platform.Data/    control plane EF Core model and migrations
  OneBiz.MigrationService/ applies migrations (and dev seed data), then exits
  OneBiz.Gateway/          YARP BFF
  OneBiz.Website/          Orchard Core multi-tenant website host (Bridge model)
  OneBiz.Website.ShopTheme/ Orchard Core shop theme (layout, styles, demo photos)
  OneBiz.Contracts/        integration event schemas
  OneBiz.Storefront/       Orchard Core module (planned)
apps/medusa/               Medusa store app (one container per tenant) and RabbitMQ event subscribers
web/shell/                 React + TypeScript shell (Vite, Vitest)
infra/keycloak/            realm export
tests/                     integration tests; tenant-isolation tests (planned)
docs/adr/                  architecture decision records
```

## Continuous integration

`.github/workflows/ci.yml` runs on every push to `main`, every pull request and on demand:

- **dotnet:** `dotnet restore --locked-mode` (each project has a `packages.lock.json`), Release build with warnings as
  errors, all tests; the integration tests start PostgreSQL, Redis and Keycloak with Testcontainers. TRX results are an artifact.
- **shell:** `npm ci`, typecheck, Vitest, production build; `web/shell/dist` is an artifact.
- **medusa:** `npm ci --ignore-scripts` on `apps/medusa`, to keep its lock file installable, then the Medusa Enterprise
  package check and its tests (`apps/medusa/license-check`).
- **security:** a Trivy filesystem scan (settings in `trivy.yaml`). The job fails on a CRITICAL vulnerability that has a fix
  and on any secret. Other severities and misconfigurations are reported only. The `security-reports` artifact holds the
  full report (`trivy-report.txt`, `trivy-report.sarif`), the CycloneDX SBOM (`sbom.cdx.json`) and the license report
  (`licenses.txt`, `licenses.json`; informational).

Every action is pinned to a full commit SHA, and Trivy runs as the official image pinned by digest: in March 2026 the
version tags of the Trivy actions were force-pushed to malicious commits, and a tag can move, a SHA or a digest cannot.
Only first-party actions are used. Dependabot (`.github/dependabot.yml`) proposes weekly updates for the actions,
NuGet and npm; the Trivy image in `TRIVY_IMAGE` is bumped by hand (its vulnerability database is fresh on every run).
The scan includes npm devDependencies, because they build the shell bundle. The license report covers npm packages;
NuGet lock files carry no license data, so .NET licenses are tracked in [docs/oss-license-register.md](docs/oss-license-register.md). To run the scan locally:
`docker run --rm -v "$PWD:/src:ro" -v "$HOME/.cache/trivy:/root/.cache/trivy" -w /src <TRIVY_IMAGE from ci.yml> fs --config trivy.yaml /src`.

## Security and licenses

- [docs/threat-model.md](docs/threat-model.md): what the platform protects, where the trust boundaries are, which
  control (and which test) covers each threat, and the known gaps of this demo, for example services that trust the
  internal network and the realm-wide `tenant-admin` role.
- [docs/oss-license-register.md](docs/oss-license-register.md): license and risk of every open-source component for a
  hosted SaaS; notable items are Redis 8 (RSALv2 / SSPL / AGPL, Valkey as the drop-in), the Medusa Enterprise packages
  that `@medusajs/medusa` depends on (proprietary, replaced by an empty stub and guarded by a check) and the ImageSharp Split License conditions.

## Roadmap

- [x] **0. Skeleton:** Aspire AppHost with Postgres, Redis, RabbitMQ, Keycloak, MailPit. [ADR-001](docs/adr/0001-module-boundaries-and-data-ownership.md) boundaries, [ADR-002](docs/adr/0002-tenant-isolation-models.md) isolation.
- [x] **1. One login:** Keycloak Organizations, BFF with OIDC + PKCE, sessions in Redis, token refresh, tenant switcher, RP-initiated and back-channel logout.
- [x] **2. Control plane:** tenants, plans, subscriptions, entitlements, RLS, isolation tests, per-plan rate limits. [ADR-003](docs/adr/0003-row-level-security-and-app-role.md) RLS and the app role, [ADR-004](docs/adr/0004-entitlements-and-rate-limits-at-the-gateway.md) entitlements and rate limits. Tenant signup moves to phase 3 with the events.
  Done so far: data model, migrations, plan catalog and current-tenant API, RLS with a least-privilege role, isolation tests.
  - [x] **2.3 Entitlements:** plan changes, gateway module policies, cached entitlements and upgrade prompts.
  - [x] **2.4 Rate limiting per plan:** tenant budgets, token buckets and retry hints on the gateway.
- [x] **3. Commerce:** Medusa per tenant, provisioning worker, SSO into admin, event adapter to RabbitMQ.
  - [x] **3.1 Event bus:** transactional outbox, `subscription.changed`, and gateway entitlement invalidation ([ADR-005](docs/adr/0005-integration-events-with-a-transactional-outbox.md)).
  - [x] **3.2 Tenant signup:** Keycloak organization with compensation, privileged `provision_tenant` function, `tenant.created` ([ADR-006](docs/adr/0006-tenant-signup-across-keycloak-and-postgres.md)).
  - [x] **3.3 Medusa per tenant:** a store container and database per tenant, store registry in the control plane, gateway forwarding with the tenant's publishable key ([ADR-007](docs/adr/0007-commerce-store-per-tenant.md)).
  - [x] **3.4 Commerce events:** Medusa subscribers publish order, customer, and payment events to RabbitMQ; Platform consumes them idempotently via an inbox into RLS-protected read models ([ADR-008](docs/adr/0008-commerce-events-into-the-control-plane.md)).
  - [x] **3.5 Admin single sign-on:** forward-auth in the gateway and just-in-time Medusa users; the Medusa token stays on the server ([ADR-009](docs/adr/0009-single-sign-on-into-the-commerce-admin.md)).
- [x] **4. Customer 360, commission ledger, notifications, reports.**
  - [x] **4.1 Commission ledger:** fee per captured payment at the plan rate in force, and a monthly statement ([ADR-010](docs/adr/0010-commission-ledger.md)).
  - [x] **4.2 Customer 360:** customers with order history and new / repeat / VIP segments from the read models.
  - [x] **4.3 Owner notifications:** order e-mail to the owner through the outbox and SMTP ([ADR-011](docs/adr/0011-owner-notifications.md)).
  - [x] **4.4 Reports API:** monthly sales summary per currency, a Pro module.
- [x] **5. Website builder:** Orchard Core tenants, storefront module that pulls products from Medusa.
  - [x] **5.1 Sites host:** Orchard Core with one site tenant per platform tenant ([ADR-012](docs/adr/0012-tenant-websites-on-orchard-core.md)).
  - [x] **5.2 Site provisioning:** desired state from platform events, resync on start ([ADR-013](docs/adr/0013-desired-state-site-provisioning.md)).
  - [x] **5.3 Site admin single sign-on:** Keycloak sign-in with the organization and role rule ([ADR-014](docs/adr/0014-single-sign-on-into-the-site-admin.md)).
  - [x] **5.4 Storefront:** product grid and product pages read from the Medusa Store API on the server ([ADR-015](docs/adr/0015-storefront-reads-the-commerce-store-server-side.md)).
  - [x] **5.5 Origin per site:** `https://{slug}.dev.localhost:7010/`, host-based site shells, redirect URIs registered by the platform ([ADR-016](docs/adr/0016-one-browser-origin-per-tenant-site.md)).
- [x] **6. React shell:** app switcher, upgrade prompts, tenant switcher, OSS admins launched from the shell ([ADR-017](docs/adr/0017-one-react-shell-instead-of-micro-frontends.md)).
  - [x] **6.1 Shell skeleton:** Vite + React + TypeScript, Vitest, Aspire resource.
  - [x] **6.2 Shell through the BFF:** served by the gateway on the app origin, CSP, session bootstrap, quiet re-login.
  - [x] **6.3 Top bar:** app switcher, plan badges, upgrade from a module page.
  - [x] **6.4 Module pages:** Dashboard, Customers with profiles, Reports, Billing.
  - [x] **6.5 Tenant switcher:** session tenant outside the ticket, tenant precondition (409), order deep link from the owner e-mail.
  - [x] **6.6 Admin launch:** Medusa and Orchard admins in a new tab with the tenant in the launch link, no framing.
- [x] **7. CI, supply chain:** build/test, Trivy, SBOM, license report, threat model.
  - [x] **7.1 CI:** GitHub Actions for build, tests and the shell; Trivy scan with gates, CycloneDX SBOM and license report; NuGet lock files; actions pinned by SHA, Trivy by digest.
  - [x] **7.2 License register:** every OSS application, image and key library with its license, use and risk ([docs/oss-license-register.md](docs/oss-license-register.md)).
  - [x] **7.3 Threat model:** assets, trust boundaries, controls with their tests, known gaps and what changes for production ([docs/threat-model.md](docs/threat-model.md)).

## What is real, what is mocked

Planned to be real: identity and SSO, tenant isolation, entitlement enforcement, event flow, idempotent consumers.
Mocked or simplified: payments (a fake provider), invoices (no PDF), one or two tenants, no production hardening.

## License

MIT. See [LICENSE](LICENSE). Third-party components keep their own licenses.
