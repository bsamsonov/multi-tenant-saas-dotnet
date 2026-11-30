# ADR-015: Storefront reads the commerce store server-side

- **Status:** accepted
- **Date:** 2026-11-29

## Context

Each platform tenant has its own Medusa v2 commerce store running in an isolated container with its own database
([ADR-007](0007-commerce-store-per-tenant.md)), reachable inside the cluster by service-discovery name
(`http://medusa-<tenant>`) and scoped by a per-store publishable API key recorded in the control plane. Tenants on the
Growth plan and above also receive an Orchard Core website shell on the shared `OneBiz.Website` host, served through
`OneBiz.Gateway` on a separate sites origin (`https://localhost:7010/{slug}/`, configured by `Website:PublicOrigin`)
that carries no gateway BFF session ([ADR-012](0012-tenant-websites-on-orchard-core.md)).

[ADR-013](0013-desired-state-site-provisioning.md) converges each tenant's website shell through idempotent
`PUT /host/api/onebiz/sites/{slug}` calls and writes the tenant's Medusa `StoreUrl` and `PublishableKey` into the
tenant's Orchard site settings as `OneBizCommerceSettings` (`src/OneBiz.Website.Provisioning/OneBizCommerceSettings.cs`).
[ADR-014](0014-single-sign-on-into-the-site-admin.md) lets tenant admins sign in to `/{slug}/admin` via Keycloak SSO to
edit their site's pages. What remains is letting a tenant's public website display products from its own Medusa store.

Connecting an Orchard Core multi-tenant website to per-tenant Medusa stores raises five design questions:

- Where store reads should execute so the public sites origin does not expose internal store addresses, require browser
  CORS/BFF wiring, or lose server-rendered HTML for visitors and search engines.
- How to cache catalog responses in a shared Orchard Core host without leaking data across tenants or serving stale
  entries after a site's commerce settings change.
- How to isolate public site pages from store outages, misconfiguration, or malformed handles so an unavailable store
  never takes down a tenant's CMS pages.
- How to configure outbound HTTP calls from an Orchard Core tenant DI container, which does not inherit the host's
  `ConfigureHttpClientDefaults` or standard resilience pipeline registry.
- How to roll out the storefront module to both newly provisioned sites and existing sites without overwriting pages
  that owners have already customized.

## Decision

A dedicated Orchard Core module, `OneBiz.Website.Storefront` (`src/OneBiz.Website.Storefront/`), reads each tenant's own
Medusa store server-side using the `OneBizCommerceSettings` stored on that tenant shell, renders both a placeable
**Product grid** widget and product detail pages in the site theme, caches only successful responses in the shared
`IMemoryCache` under a tenant- and settings-scoped key, and isolates store failures from page rendering.

**Server-side storefront module, widget, and product pages**

- `OneBiz.Website.Storefront` (`src/OneBiz.Website.Storefront/Manifest.cs`, referenced by
  `src/OneBiz.Website/OneBiz.Website.csproj`) declares dependencies on `OrchardCore.Contents` and
  `OrchardCore.Widgets`. `Startup` (`src/OneBiz.Website.Storefront/Startup.cs`) returns immediately when
  `shellSettings.IsDefaultShell()` is true, keeping the internal `Default` tenant (`/host`) free of storefront routes
  and services.
- `Migrations` (`src/OneBiz.Website.Storefront/Migrations.cs`) registers the `ProductGrid` widget content type
  (`Stereotype("Widget")`) with `ProductGridPart` (`src/OneBiz.Website.Storefront/ProductGridPart.cs`: optional
  `Heading` up to `MaxHeadingLength = 100` characters, `Limit` 1–50 defaulting to `DefaultLimit = 12`). Site admins can
  place `ProductGrid` inside any page's `FlowPart`; `ProductGridPartDisplayDriver`
  (`src/OneBiz.Website.Storefront/Drivers/ProductGridPartDisplayDriver.cs`) validates editor input with
  `ProductGridPartValidator` and normalizes stored out-of-range limits (`NormalizeLimit`) back to `12` at display time.
- `ProductController` (`src/OneBiz.Website.Storefront/Controllers/ProductController.cs`) serves anonymous product pages
  at `[HttpGet("products/{handle}")]` (publicly `/{slug}/products/{handle}` under the tenant's URL prefix) using the
  site's theme (`Views/Product/Details.cshtml` and `Views/Product/Unavailable.cshtml`).
- Both `ProductGridPartDisplayDriver` and `ProductController` read through `StorefrontCatalog`
  (`src/OneBiz.Website.Storefront/StorefrontCatalog.cs`) and `MedusaStoreClient`
  (`src/OneBiz.Website.Storefront/MedusaStoreClient.cs`), which calls the read-only Medusa v2 Store API server-side:
  `GET /store/regions?limit=1` followed by `GET /store/products` with `limit`,
  `fields=id,title,handle,description,thumbnail,variants.calculated_price`, `region_id` (from the first region, if any),
  and optional `handle`, sending the site's publishable key in header `x-publishable-api-key`. Prices select the lowest
  variant `calculated_price` and format invariantly as `<amount> <CURRENCY>` (for example `6.00 EUR` via
  `Price.Format()` in `src/OneBiz.Website.Storefront/StoreModels.cs`).
- The browser never talks to Medusa and never sees the internal store URL (`http://medusa-<tenant>`). In
  `src/OneBiz.AppHost/AppHost.cs`, `website` references each store's `http` endpoint (`website.WithReference(...)`) so
  service discovery resolves the recorded URL; `AppHost.cs` deliberately omits `WaitFor` on the stores so a store that
  is still starting only causes the storefront to show its unavailable message rather than blocking the website host.
- Razor views (`Views/ProductGridPart.cshtml`, `Views/Product/Details.cshtml`) HTML-encode all store fields and escape
  product links with `Uri.EscapeDataString`; `MedusaStoreClient.GetAbsoluteHttpUrl` accepts only absolute `http` or
  `https` thumbnail URLs and drops anything else (such as `javascript:` or relative paths).

**Shared `IMemoryCache` with tenant- and settings-scoped keys**

- `StorefrontCatalog` reads `OneBizCommerceSettings` from the tenant's `ISiteService` on every call and caches
  successful results in `IMemoryCache` for `StorefrontOptions.EffectiveCacheDuration` (`OneBiz:Storefront:CacheDuration`,
  default `60` seconds in `src/OneBiz.Website.Storefront/StorefrontOptions.cs`; non-positive values fall back to the
  default).
- Because `IMemoryCache` is shared across all Orchard shells in the host process, `StorefrontCatalog.CacheKey` builds
  every key as `OneBiz.Storefront|{shellSettings.Name}|{connection.BaseUrl}|{keyHash}|{operation}`, where `keyHash` is
  the lowercase hex `SHA-256` hash of `PublishableKey` (never the raw key) and `operation` is `products:{limit}` or
  `product:{handle}`.
- Only `StoreResultStatus.Success` outcomes are cached; `NotConfigured` and `Unavailable` results are never cached so
  recovering stores or newly connected settings take effect immediately. Updating a tenant's store URL or publishable
  key via provisioning produces new cache keys automatically without explicit invalidation.

**Failure isolation and input validation**

- Store calls never throw into Razor or MVC page rendering. `MedusaStoreClient` catches `HttpRequestException`,
  request-timeout `OperationCanceledException`, non-2xx HTTP status codes, `JsonException`, and `InvalidDataException`,
  logs a warning with the store authority (never the publishable key), and returns a typed `StoreResult<T>`
  (`src/OneBiz.Website.Storefront/StoreModels.cs`) with status `Success`, `NotConfigured`, or `Unavailable`.
- On a CMS page containing a `ProductGrid` widget (`Views/ProductGridPart.cshtml`), the page still returns `200 OK`
  when the store is absent or down: `NotConfigured` renders `StorefrontTexts.NotConnected`
  (`"This store is not connected yet."`), `Unavailable` renders `StorefrontTexts.Unavailable`
  (`"Products are temporarily unavailable."`), and an empty catalog renders `StorefrontTexts.NoProducts`
  (`"No products yet."`) (`src/OneBiz.Website.Storefront/StorefrontTexts.cs`).
- On `/{slug}/products/{handle}`, `ProductController.IsValidHandle` validates the handle against
  `^[a-z0-9]+(?:-[a-z0-9]+)*\z` with `MaxHandleLength = 100` before calling `StorefrontCatalog` or the store; invalid
  handles return `404` immediately without outbound HTTP traffic. A valid handle returns `404` when the site has no
  commerce settings (`NotConfigured`) or when no product matches the handle (`StringComparison.Ordinal`), and returns
  `503 Service Unavailable` with `Views/Product/Unavailable.cshtml` when the store is `Unavailable`.

**Tenant-scoped HTTP client, service discovery, and bounded retries**

- Orchard Core builds a separate DI container per tenant shell that does not inherit the host's
  `ConfigureHttpClientDefaults` from `OneBiz.ServiceDefaults`. `OneBiz.Website.Storefront.Startup` therefore registers
  `MedusaStoreClient` as a typed `HttpClient` and calls `.AddServiceDiscovery()` explicitly so `http://medusa-<tenant>`
  resolves from Aspire's service-discovery configuration.
- `AddStandardResilienceHandler()` from `OneBiz.ServiceDefaults` cannot be attached inside a tenant container because
  its resilience pipeline registry is a host-level singleton that does not know about tenant-registered clients.
  Instead, each outbound store call is bounded by an overall timeout (`StorefrontOptions.RequestTimeout`, default `5` seconds)
  combined with `TransientRetryHandler`, a small tenant-local `DelegatingHandler` for idempotent `GET` requests: at most 2
  retries (after 100 and 300 ms, 2 seconds per attempt) on `HttpRequestException`, 408, 429 and 5xx. It is registered
  before service discovery, so each attempt resolves the store name again.

**Rollout for new and existing sites**

- `OneBizStorefront.recipe.json` (`src/OneBiz.Website.Provisioning/Recipes/OneBizStorefront.recipe.json`) enables
  `OneBiz.Website.Storefront` and seeds a `ProductGrid` widget (`Heading: "Our products"`, `Limit: 12`) inside the
  `FlowPart` of the initial `Welcome` home page, so newly provisioned sites display their catalog out of the box.
- For existing sites provisioned before this module existed, `SiteProvisioningService.ApplyAsync`
  (`src/OneBiz.Website.Provisioning/SiteProvisioningService.cs`) calls `EnsureStorefrontFeatureEnabledAsync` on every
  `PUT` that converges a running site (including startup resync from [ADR-013](0013-desired-state-site-provisioning.md)).
  Enabling `OneBiz.Website.Storefront` runs `Migrations` to register the `ProductGrid` widget type and activates
  `/{slug}/products/{handle}`, while deliberately leaving the site's existing pages untouched so owner edits are never
  overwritten.

## Consequences

- **Zero browser exposure to Medusa and server-rendered catalog pages (positive).** Public visitors receive full HTML
  for product grids and product pages without JavaScript, CORS configuration, or gateway Store API routes on the sites
  origin, and internal `http://medusa-<tenant>` addresses stay inside the server network.
- **Tenant-isolated caching and automatic settings cutover (positive).** Scoping `IMemoryCache` keys by shell name,
  store URL, and publishable-key hash prevents cross-tenant cache reads and immediately switches keys when provisioning
  updates `OneBizCommerceSettings`, while skipping failures avoids caching transient outages.
- **Graceful degradation for CMS pages (positive).** A missing, starting, or failing Medusa container never breaks
  rendering of a tenant's home page or other CMS pages; product detail routes cleanly distinguish `404` (invalid handle,
  unconfigured store, unknown product) from `503` (store outage).
- **Safe convergence for existing sites (positive).** Enabling the feature on `PUT` gives older sites the widget type
  and product routes without mutating their published pages.
- **Per-tenant HTTP client configuration and two-call cold path (negative).** Tenant shells cannot reuse the host's
  `ConfigureHttpClientDefaults` or standard resilience handler, so service discovery, timeouts, and retries must be
  maintained on the module's client. Each cold cache miss makes two sequential HTTP requests (`/store/regions?limit=1`
  then `/store/products`) to Medusa.
- **Stale catalog data up to the cache TTL (accepted risk).** Product edits or price changes in Medusa take up to
  `OneBiz:Storefront:CacheDuration` (default `60` seconds) to appear on the storefront.
- **Single-region pricing (accepted risk).** `MedusaStoreClient` always queries `region_id` from the first region
  returned by `/store/regions?limit=1`; multi-region or visitor-selected currencies are not supported in this prototype.
- **Publishable key stored in site settings (accepted risk).** `OneBizCommerceSettings` stores Medusa's publishable API
  key in the tenant's Orchard database. In Medusa v2 a publishable key is public by design (it scopes Store API reads to
  a sales channel rather than authenticating an admin), and `StorefrontCatalog` never logs it or places it in cache keys.
- **Process-local cache (accepted risk).** `IMemoryCache` is local to one `OneBiz.Website` instance; scaling out to
  multiple website replicas would multiply cache misses until replaced with a distributed cache.

## Update 2026-11-30: cart and checkout

The storefront now also writes to the store, still server-side only. `MedusaCartClient` (`src/OneBiz.Website.Storefront/Cart/`)
calls the Store API cart, shipping, payment and completion endpoints without retrying writes; the browser holds only the cart
id, protected with the site's data protection keys, in an `HttpOnly` cookie, so a cart of one site is not readable on another.
Completing a cart is idempotent in Medusa: the cookie is kept until the order exists, so a repeated submit ends on the same order.

## Alternatives considered

- **Client-side JavaScript calling the Medusa Store API through `OneBiz.Gateway`.** Would require exposing Store API
  proxy routes on the sites origin or configuring cross-origin CORS, leaks store URL/key wiring to the browser, loses
  server-rendered HTML for SEO, and breaks when JavaScript is disabled. Rejected.
- **Syncing Medusa products into Orchard Core content items.** Duplicates catalog data across two databases, introduces
  sync lag and drift, and requires event consumers and reconciliation in `OneBiz.Website`, violating the control-plane
  and data-ownership boundaries ([ADR-007](0007-commerce-store-per-tenant.md),
  [ADR-013](0013-desired-state-site-provisioning.md)). Rejected.
- **Headless Orchard Core with a separate storefront frontend.** Cleanly separates CMS content from commerce rendering,
  but adds another frontend application to build, deploy, and route per tenant, undermining the single-host Orchard Core
  Bridge model ([ADR-012](0012-tenant-websites-on-orchard-core.md)). Rejected.
- **Orchard Core's dynamic/shape cache instead of a data cache.** Caches rendered HTML fragments rather than typed
  catalog data, making it harder to scope invalidation strictly by `OneBizCommerceSettings` (store URL + key hash),
  share caching semantics between the widget and `ProductController`, and guarantee that failure states are never cached.
  Rejected.
