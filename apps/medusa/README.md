# OneBiz commerce store (Medusa v2)

The commerce module of OneBiz. Every tenant gets its own instance of this app and its own PostgreSQL database
(silo model); the image is the same for all tenants, everything tenant-specific comes from the environment.

| Variable | Meaning |
|---|---|
| `DATABASE_URL` | the tenant's store database |
| `JWT_SECRET`, `COOKIE_SECRET` | Medusa signing secrets (Aspire parameters) |
| `ONEBIZ_TENANT_NAME` | shown in the store name and product titles |
| `ONEBIZ_TENANT_SLUG` | tenant slug attached to outgoing commerce events |
| `RABBITMQ_URL` | AMQP connection URI used to publish events to `onebiz.events` |
| `MEDUSA_ADMIN_EMAIL`, `MEDUSA_ADMIN_PASSWORD` | the store admin, created on first start |
| `ONEBIZ_SSO_SECRET` | shared secret of the gateway's single sign-on call (see below); without it the endpoint answers 503 |
| `ONEBIZ_DEMO_ASSETS_URL` | optional: public folder of the demo photos; when set, `src/scripts/seed-demo-shop.ts` runs after the base seed |
| `ONEBIZ_DEMO_SHOP` | optional: name of the demo catalog in `src/scripts/demo-shops/` (`golden-crust` default, `plum-praline`); an unknown name stops the script and lists the names |
| `MEDUSA_BACKEND_URL` | public API URL of the admin SPA (the gateway, e.g. `https://localhost:7008/apps/commerce`); a build argument of the image, baked in at `medusa build` |

On start the container runs `medusa db:migrate`, then `src/scripts/seed-tenant.ts` (idempotent: admin user, EUR
region, stock location, courier shipping, sales channel, three bakery products, and a publishable key titled
`OneBiz storefront`), then (with `ONEBIZ_DEMO_ASSETS_URL`) the demo catalog once, then `medusa start` on port 9000. A store marked `onebiz_demo_shop` is
never touched again; a failed run resumes. The catalogs are plain data; `npm test` checks them (unique handles and SKUs, existing
categories, existing photo files).

## Events

Subscribers in `src/subscribers/` handle `order.placed`, `customer.created`, and `payment.captured`, load the
entity through `query.graph`, and publish snake_case JSON envelopes to the durable topic exchange `onebiz.events`
(`commerce.order.placed`, `commerce.customer.created`, `commerce.payment.captured`) with publisher confirms.
Monetary amounts are serialized as decimal strings. Each `event_id` is a deterministic RFC 9562 UUID v5 over
`${tenantSlug}:${medusaEventName}:${entityId}` in namespace `5b0e7a3c-2f4d-4c1e-9a6b-8d3f1e2c4b70`, so re-emitted
events deduplicate cleanly in the Platform inbox. There is no transactional outbox on the Medusa side: a broker
outage loses the event (accepted for this POC; production would add a Redis event bus with retries or a
reconciliation job against the Admin API).

The AppHost builds the image from this folder and starts one container per tenant. Browsers do not call it
directly: the gateway forwards `/apps/commerce/store/**` to the tenant's store and adds the publishable key.

## Admin and single sign-on

The admin SPA is served at `/apps/commerce/app` (`admin.path` in `medusa-config.ts`), so the gateway forwards the
same path and asset URLs work unchanged. The SPA calls the API at `MEDUSA_BACKEND_URL`, which is the gateway.
Nobody logs in to Medusa itself: for a tenant admin the gateway asks `POST /onebiz/sso/token`
(`src/api/onebiz/sso/token/route.ts`) for a 15-minute admin JWT and adds it to the proxied `/admin/**` calls.
The endpoint requires the `x-onebiz-sso-secret` header (`ONEBIZ_SSO_SECRET`), takes
`{ subject, email, email_verified, first_name?, last_name? }`, creates the Medusa user just in time (or links the
existing user with the same email) and returns `{ token, expires_in, user_id }`. The seeded emailpass admin stays,
because the migration service logs in with it. Medusa has no roles in the MIT edition, so every user created this way
is a full store admin; the gateway lets only `tenant-admin` through.

## File storage

Uploaded files (product images) use the local file provider, configured in `medusa-config.ts`: files go to `static/`
(served by the store at `/static`, a volume in the AppHost, owned by the `node` user in the image) and their public URL is
`${MEDUSA_BACKEND_URL}/static/...`, which the gateway forwards (`/apps/commerce/static/**`). `MEDUSA_BACKEND_URL` is
therefore also read at run time (the Dockerfile sets it from the build argument). The local provider is meant for
development; a production store would use an object storage provider.

Local build: `npm ci && JWT_SECRET=x COOKIE_SECRET=x MEDUSA_BACKEND_URL=https://localhost:7008/apps/commerce npx medusa build`.

## Enterprise packages

`@medusajs/medusa` depends on `@medusajs/rbac`, `@medusajs/auth-oidc` and `@medusajs/audit`, which are proprietary
(Medusa Enterprise). We have no license for them, so they are not installed: `package.json` maps the three names to the
empty MIT package in `stubs/medusa-enterprise` (as direct dependencies and as `overrides`), and the stub throws if
anything loads it. Medusa loads these packages only for a licensed feature, so the store runs without them.

`license-check/check-enterprise-packages.mjs` fails if the lock file or the installed `node_modules` contains a real copy,
if any `@medusajs/*` package in the lock has a license other than MIT, if `package.json` no longer maps the three names
to the stub (dependencies and `overrides`), or if `stubs/` is anything but the reviewed stub (exactly `index.js` with a
pinned sha256 and a minimal `package.json`, no symlinks; change `STUB_INDEX_SHA256` in the check together with the stub). The Docker build runs it after each
`npm ci` (`--require-installed`), CI runs it and its tests (`node --test license-check/*.test.mjs`). Run it locally with
`node license-check/check-enterprise-packages.mjs`.

To upgrade Medusa: change the `@medusajs/*` versions in `package.json`, run `npm install`, then
`node --test license-check/*.test.mjs && node license-check/check-enterprise-packages.mjs`. If the check reports a new
`@medusajs/*` package with a non-MIT license, read its license first; add it to the stub mapping only if it is
Enterprise, and never edit the check to allow it without that review. Then update `docs/oss-license-register.md` and
verify the store still builds and starts (`medusa build`, `db:migrate`).
