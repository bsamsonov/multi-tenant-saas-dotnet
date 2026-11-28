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

On start the container runs `medusa db:migrate`, then `src/scripts/seed-tenant.ts` (idempotent: admin user, EUR
region, stock location, courier shipping, sales channel, three bakery products, and a publishable key titled
`OneBiz storefront`), then `medusa start` on port 9000.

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

Local build: `npm ci && JWT_SECRET=x COOKIE_SECRET=x npx medusa build`.
