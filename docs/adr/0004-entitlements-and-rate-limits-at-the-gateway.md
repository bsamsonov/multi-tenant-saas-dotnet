# ADR-004: Entitlements and rate limits at the gateway

- **Status:** accepted
- **Date:** 2026-11-28

## Context

Each tenant is on a plan. The plan decides which modules the tenant may use (storefront, commerce, CRM, inventory,
reports) and how many requests it may send. The Platform owns plans and subscriptions
([ADR-001](0001-module-boundaries-and-data-ownership.md)). The modules are third-party applications we do not want
to patch, and the gateway is the only public entry point. The questions are where to enforce these rules, and
how to keep the enforcement correct when plans change or the Platform is down.

## Decision

Enforce both rules once, in the YARP/BFF gateway. Modules do not know about plans.

**Module entitlements**

- Each module has an ASP.NET Core authorization policy `module:<id>` (`ModuleEntitlementHandler`). It works on
  minimal API endpoints and on YARP routes alike, because both use the standard authorization middleware.
- The tenant comes from the server-side session, never from a browser header. The handler re-checks that the
  tenant is in the organization claim of the current access token (`TenantClaims.HasMembership`), so a removed
  member loses access when the token is refreshed (`TokenRefresher` renews it before it expires).
- Entitlements come from Platform `GET /api/tenant` and are cached with HybridCache: local memory for 30 seconds
  (L1), Redis for 5 minutes (L2). The cache key contains a per-tenant generation stored in Redis.
- After a successful proxied `POST /api/subscription` the gateway writes a new generation and removes the previous
  entry. An in-flight lookup can fill only the old key, and every later request on any gateway instance uses the new
  one. Invalidation runs with `CancellationToken.None`, because the Platform has already committed the change.
- Fail closed. A failed lookup (HTTP error, bad JSON, timeout, open circuit, Redis error) returns `503`, or `403`
  if the Platform refused the token. Failures are never cached: factories throw, and HybridCache stores only
  successful results. A response for another tenant is treated as a denial.
- A denied module returns `403 application/problem+json` with `module`, `currentPlan`, `upgradeTo` (the first plan
  that includes the module, from the cached plan catalog) and `upgradeUrl`. The catalog is only advice: if it is
  unavailable, `upgradeTo` is `null` and the denial stays.
- The plan change itself (Platform `POST /api/subscription`, tenant admin only) runs in one database transaction:
  a conditional `UPDATE ... WHERE id = @id AND status = 'Active'` ends the old subscription, then the new one is
  inserted. The partial unique index on active subscriptions (`status = 'Active'`) arbitrates races. A lost race
  or a unique violation returns `409`, and the client retries.

**Rate limiting**

- The built-in ASP.NET Core limiter with a token bucket, partitioned by `tenant:<slug>:<plan>`. The bucket holds a
  minute's budget (Free 60, Growth 300, Pro 1200, Business 3000, Enterprise 10000) and refills continuously.
  Anonymous callers are limited per user or per IP.
- The partitioner is synchronous and the plan lookup is not, so `TenantPlanMiddleware` resolves the plan first
  and passes it to the limiter in a request feature. It runs only for endpoints that opted in, which includes YARP
  routes.
- Fail-safe to Free: an unknown plan or a failed lookup uses the Free bucket. After a failed lookup the gateway
  skips plan resolution for that tenant for a short cooldown (default 5 seconds), so an outage does not turn
  every request into a slow call to the Platform.
- Order: the CSRF header check, then authentication, then the plan middleware, then the limiter, then
  authorization. Requests without the CSRF header never consume a tenant's budget.
- A rejected request gets `429` with `Retry-After` and a problem body naming the plan and the limit.

## Consequences

- One enforcement point. Modules stay simple, and adding a module means adding a name to the route map and a
  plan entry in the Platform.
- Module routes depend on Platform availability: if the cache is cold and the Platform is down, module requests
  return `503`. This is the cost of failing closed, and the cache absorbs short outages.
- Rate limits are per gateway instance, so with N instances a tenant can send up to N times its budget. This is
  acceptable for the demo, and the real fix is an edge or distributed limiter.
- Every checked request costs a local cache lookup and the generation read, which is one Redis `GET` per request.
- Invalidation from the gateway only sees plan changes that went through it. In phase 3 the Platform publishes
  `subscription.changed`, and the gateway invalidates from that event (with the version it carries) instead.
- A plan change is visible to the tenant at once on the gateway that proxied it and on all others through the
  shared generation. Other changes to the plan catalog wait for cache expiry.

## Alternatives considered

- **Check in each module.** Duplicates the rule in every application, and we do not control the code of the
  commerce engine or the site builder. Rejected.
- **Entitlements as token claims.** No lookup at request time, but claims stay stale until the token refreshes, and
  revoking a module would take as long as the token lifetime. Rejected as the primary source. Membership is still
  read from the token, because it changes rarely and is already authoritative there.
- **`IDistributedCache` or `IMemoryCache` only.** Redis only costs a network call on every request, and memory
  only leaves each gateway instance with its own stale view. HybridCache gives both layers, and request coalescing
  against cache stampedes.
- **Redis-based distributed rate limiter.** Gives exact limits across instances, but adds a Redis call and a new
  failure mode on every request, including rejected ones. Deferred until more than one gateway instance matters.
- **`SERIALIZABLE` isolation or `SELECT ... FOR UPDATE` for the plan change.** Both work, but serialization
  failures and row locks need retry loops or lock management. The conditional update plus the partial unique index
  is simple, lock-light, and turns every race into a clear `409`.
