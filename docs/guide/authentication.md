# How a request is authenticated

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
