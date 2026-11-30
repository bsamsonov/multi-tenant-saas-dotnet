# Commerce (Medusa)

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

## Commerce admin (single sign-on)

A tenant admin opens `/apps/commerce/app/` on the gateway and lands in the Medusa admin of the selected tenant's
store without a second login ([ADR-009](../adr/0009-single-sign-on-into-the-commerce-admin.md)). The gateway decides
who enters: a session, the `tenant-admin` role granted by the selected tenant's organization and the `commerce` entitlement;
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
