# OneBiz commerce store (Medusa v2)

The commerce module of OneBiz. Every tenant gets its own instance of this app and its own PostgreSQL database
(silo model); the image is the same for all tenants, everything tenant-specific comes from the environment.

| Variable | Meaning |
|---|---|
| `DATABASE_URL` | the tenant's store database |
| `JWT_SECRET`, `COOKIE_SECRET` | Medusa signing secrets (Aspire parameters) |
| `ONEBIZ_TENANT_NAME` | shown in the store name and product titles |
| `MEDUSA_ADMIN_EMAIL`, `MEDUSA_ADMIN_PASSWORD` | the store admin, created on first start |

On start the container runs `medusa db:migrate`, then `src/scripts/seed-tenant.ts` (idempotent: admin user, EUR
region, stock location, courier shipping, sales channel, three bakery products, and a publishable key titled
`OneBiz storefront`), then `medusa start` on port 9000.

The AppHost builds the image from this folder and starts one container per tenant. Browsers do not call it
directly: the gateway forwards `/apps/commerce/store/**` to the tenant's store and adds the publishable key.

Local build: `npm ci && JWT_SECRET=x COOKIE_SECRET=x npx medusa build`.
