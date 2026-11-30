# Signup, plans and rate limits

## Signup

Any logged-in user can create a business with Platform `POST /api/tenants` and `{ "slug": "bakery-c", "name": "Bakery C" }`
(through the BFF: `POST /api/platform/tenants`, with `X-CSRF: 1`). The slug becomes the Keycloak organization alias:
3–40 lowercase letters, digits and single hyphens, not a reserved name. The platform first creates the organization
and makes the caller its admin through the Admin REST API (service account of the confidential client
`onebiz-provisioner`): member, the group `admins`, the role `tenant-admin` mapped to that group, the caller in the group. Then one transaction stores the tenant, its `free` subscription and `tenant.created` in the
outbox. If a later step fails, the platform deletes the organization again: an organization without a tenant row
is harmless, a tenant without an organization could not be used. A taken slug returns `409`. Organization create
is never retried automatically, so a lost response cannot turn into a false `409`.
`onebiz_app` still cannot insert tenants: it may only execute the `SECURITY DEFINER` function `provision_tenant`,
which validates its arguments and sets `app.tenant_id` only for its own subscription insert. `tenant.created` waits
in the durable queue `provisioning.tenants` for a future provisioning worker (stores are static for now, see [Commerce](commerce.md)). The current token does not list
the new organization yet: the shell re-logs in silently (`GET /bff/login`, no prompt while the Keycloak session
lives) and then selects the tenant.
The service account has `manage-realm` (create and delete organizations) and `manage-users` (add members), which
is broader than needed. Organization-scoped admin roles in Keycloak 26.7+ require fine-grained admin permissions;
narrowing it is a production follow-up. Since Keycloak 26.8.2 the Admin REST API also rejects tokens without the
`kc-admin-api` client scope (401), so the client lists it among its default scopes.

## Plans and module access

The gateway checks named authorization policies on `/apps/{module}/**` placeholder routes.
`storefront` requires the `website` entitlement. The current access token must list the selected tenant,
otherwise the gateway returns a plain `403` problem. A module outside the current plan returns
`403 application/problem+json` with the current plan, the first eligible upgrade and its API URL.
If the plan catalog is unavailable, the response has `upgradeTo: null`. An unavailable tenant entitlement
lookup returns `503`.

Tenant admins can call Platform `POST /api/subscription` with `{ "planCode": "growth" }`
(through the BFF: `POST /api/platform/subscription`, with `X-CSRF: 1`). Changes preserve subscription
history in one transaction; concurrent changes return `409`. The role is granted per
organization, through the organization's `admins` group: in the demo realm `alice` is an admin of `bakery-a` and `bakery-b`,
`carol` of `bakery-b` only, and `bob` has no role. A signup makes its creator the admin of the new organization the same way.

HybridCache keeps entitlements in Redis for five minutes and locally for 30 seconds; the plan catalog
is cached for ten minutes. Override these defaults in `Entitlements` (`Expiration`, `LocalExpiration`,
`PlanExpiration`). Successful proxied plan changes advance the shared cache generation for the selected
tenant. Subsequent lookups on any gateway use the new generation. Subscription events also advance it
when a plan changes directly on Platform.

## Rate limits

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
