# Shell (React)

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
  (`module`, `currentPlan`, `upgradeTo`, `upgradeUrl`) for the upgrade prompts.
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
  (see [Commerce](commerce.md#commerce-admin-single-sign-on)); the automatic open replaces the `/open/...` entry in the history, so Back does not open the admin again.
- **Admin entries.** The Commerce page offers tenant admins "Open the store admin", "Orders" and "Products"
  (`/apps/commerce/app/{,orders,products}?onebiz-tenant={slug}`, the slug of the tenant the page shows, in a new tab); other
  users see "Only a tenant admin can open the store admin." and no link. The Website page offers "Open the site" to everybody
  and "Open the site admin" to tenant admins, in new tabs, from the `website` field of `GET /api/platform/tenant`
  (`{ "url", "adminUrl" }`, absolute `https:` URLs only; anything else, or `null`, shows "The site is not set up yet."). Whether
  the user is a tenant admin comes from `isTenantAdmin` of `GET /bff/user` (the `tenant-admin` role that the
  server-side access token grants in the selected tenant):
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
