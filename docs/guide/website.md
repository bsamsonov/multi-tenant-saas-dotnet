# Website (Orchard Core)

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

## Site provisioning

The platform is the source of truth for which tenants have a website and pushes desired state to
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

## Site links and framing

`GET /api/platform/tenant` (and the plan-change answer) carry `website`:
`{ "url": "https://{slug}.dev.localhost:7010/", "adminUrl": "https://{slug}.dev.localhost:7010/admin" }` when the active plan
has the `website` module, else `null`. This is the desired state computed from the configured site origin
(`Website:SitesOrigin`); whether the site is already provisioned and running is not checked, so a link may briefly answer
`404` after an upgrade. On the sites listener the gateway adds `X-Frame-Options: DENY` and an extra
`Content-Security-Policy: frame-ancestors 'none'` to every response (redirects, errors and its own `429` included) of the
site admin (`/admin/**`) and of the sign-in and sign-out paths (`/signin-oidc`, `/signout-callback-oidc`, Orchard's `/Login`
and its related external-login, two-factor, recovery, `LogOff` and `AccessDenied` routes, Orchard's account pages under `/Users/**` such as `/Users/LogOff`, and the error pages under `/Error/**` such as `/Error/403`), whatever the site sent; storefront
pages keep their headers.

## Site admin sign-in

Opening `https://{slug}.dev.localhost:7010/admin` signs a tenant admin into that site's Orchard Core
admin via Keycloak single sign-on (`OneBiz.Website.Sso`, enabled only on site tenants and never on the `Default` tenant,
configured from `OneBiz:SiteSso:*` process configuration rather than the Orchard database; missing configuration registers
no scheme and fails closed while keeping public pages up). The confidential Keycloak client `onebiz-sites` uses
Authorization Code + PKCE (`S256`); its redirect URI is `https://{slug}.dev.localhost:7010/signin-oidc` (callback paths sit
at the site root). Keycloak allows a wildcard only at the end of a path, so the realm file lists no site URI: the platform
registers the exact URIs of every site it reconciles to running (see below). On callback, the module inspects the back-channel access token and ID token and admits only users who belong
to the Keycloak organization whose alias matches the site slug (ordinal comparison), hold the `tenant-admin` role in that same organization,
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
Demo users `alice`, `bob` and `carol` in `infra/keycloak/onebiz-realm.json` have fixed UUIDs so re-importing the realm on Keycloak
restart preserves their `sub` claim and existing Orchard external login links.

## Site redirect URIs in Keycloak

Before the platform pushes a running site (`PUT`), the reconciler adds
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

## Storefront

The `OneBiz.Website.Storefront` module (enabled by the `OneBizStorefront` recipe and on every `PUT` for a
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

## Shop on the site

The same module serves a complete shop without JavaScript (forms and POST-redirect-GET; one small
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

## Shop theme and landing page

`OneBiz.Website.ShopTheme` (an Orchard theme, no base theme; new sites get it from the recipe,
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

## Demo shop

`OneBiz:DemoShop:Sites` maps a site slug to the name of a demo content set (empty by default), for example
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
