# Events and read models

Integration events use plain JSON with `event_id` (UUID v7), `tenant_id`, `type`, `occurred_at` (ISO 8601),
and `payload`. RabbitMQ routes them through the durable topic exchange `onebiz.events` with the event type
as both the routing key and AMQP type. Platform saves `subscription.changed` in the PostgreSQL outbox in
the same transaction as the plan change. Wolverine delivers it after commit. Gateway instances compete
for messages on `gateway.entitlements`, bound to `subscription.*`, and invalidate the shared Redis cache.

Medusa stores publish `commerce.order.placed`, `commerce.customer.created`, and `commerce.payment.captured`
as plain JSON to `onebiz.events` with `tenant_slug`, decimal strings, and a deterministic UUID v5 `event_id`.
Platform consumes `commerce.#` from `platform.commerce`, resolves `tenant_slug` to `tenant_id`, and writes
an `inbox_events` deduplication row in the same database transaction as the `commerce_orders` and
`commerce_customers` read models (all protected by forced RLS). Tenant admins read them via
`GET /api/commerce/orders` and `GET /api/commerce/customers` (or `/api/platform/commerce/**` through the BFF).

Each new `commerce.payment.captured` event also appends an entry to `commission_entries` in the same
transaction, rated at the tenant's subscription plan in effect at `captured_at` (`onebiz_app` cannot
`UPDATE` or `DELETE` ledger rows, and forced RLS isolates tenants). Tenant admins read monthly summaries
via `GET /api/billing/statement?period=YYYY-MM` (or `/api/platform/billing/statement` through the BFF),
which returns the active subscription, per-currency totals, and the latest 50 entries for the period.

Customer 360 is computed directly from `commerce_customers` and `commerce_orders` at query time, with no
separate projection or table. Tenant admins query `GET /api/crm/customers` (with optional `segment`, `limit`,
and `offset`) and `GET /api/crm/customers/{customerId}` (or `/api/platform/crm/**` through the BFF) for
per-currency captured lifetime value, order timelines, and database-evaluated segments: `vip` once a customer
reaches `VipMinOrders` placed orders or `VipMinLifetimeValue` captured in any single currency, `repeat` at
`RepeatMinOrders` placed orders, and `new` otherwise (configured under `Crm:Segments`, defaults 2 / 5 / 500).
Orders without a customer id are not attributed to any profile and do not count toward lifetime value.

Inserting a new order from `commerce.order.placed` also writes an `OrderPlacedNotification` message to the
PostgreSQL outbox in the same projection transaction, routed to Wolverine's durable local queue
`order-notifications`. Its handler loads the owner address from `tenant_notification_settings` (a tenant-owned table with forced RLS,
written at signup from the verified `email` claim or seeded in dev, avoiding Keycloak calls on the hot path) and the order under RLS,
then sends a plain-text email over SMTP to MailPit with MailKit (`Notifications:From` and `Notifications:AppBaseUrl`).
SMTP failures retry with cooldown before moving to the error queue; delivery is at-least-once, and a deterministic
`Message-Id` (`<order-{orderId}.{tenantSlug}@onebiz.test>`) lets mail clients collapse duplicates. The mail's order link is
`{Notifications:AppBaseUrl}/open/{tenantSlug}/orders/{orderId}`, a shell route that switches to the order's tenant after a
membership check and a click (see [Shell](shell.md)).

The owner dashboard reads `GET /api/reports/summary?period=YYYY-MM` (tenant admins; `/api/platform/reports/summary` through the BFF),
a Pro-plan module (`reports`) enforced at the gateway with the same upgrade response as other gated modules. For one UTC calendar month
(default: current) it returns per-currency orders placed and order value (by `placed_at`), revenue, commission and net revenue
(by capture time, from the commission ledger), a per-day series, and the top 5 customers by revenue per currency. Currencies are never
summed together, and all queries run in one read-only `REPEATABLE READ` transaction, so the figures reconcile.
