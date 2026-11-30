# ADR-008: Commerce events into the control plane

- **Status:** accepted
- **Date:** 2026-11-28

## Context

[ADR-007](0007-commerce-store-per-tenant.md) gives each tenant its own Medusa store and PostgreSQL database (the Silo
model), whereas the control plane is pooled and protected by row-level security
([ADR-003](0003-row-level-security-and-app-role.md)). The control plane needs visibility into store activity—orders,
customers, and captured payments—for tenant reporting and future billing, without coupling itself to Medusa's internal
database schema or connecting to every store database.

[ADR-005](0005-integration-events-with-a-transactional-outbox.md) established RabbitMQ on the `onebiz.events` topic
exchange for integration events published by the Platform through Wolverine's transactional outbox. Here the publisher
is a third-party Node.js application (Medusa) that has no Wolverine runtime and does not share the control plane's
database or tenant UUIDs.

## Decision

**Event contract and deterministic IDs**

- Commerce events follow the snake_case JSON envelope from
  [ADR-005](0005-integration-events-with-a-transactional-outbox.md), with one difference: the header carries
  `tenant_slug` instead of `tenant_id` (`ICommerceEvent` in `src/OneBiz.Contracts/CommerceEvents.cs`). Each store only
  knows its slug (`ONEBIZ_TENANT_SLUG`, injected by `OneBiz.AppHost` alongside `RABBITMQ_URL`); tenant UUIDs are
  generated in the control plane and resolved on consume.
- Three event types are defined: `commerce.order.placed`, `commerce.customer.created`, and `commerce.payment.captured`.
  Monetary amounts (`total`, `amount`) travel as decimal strings (`JsonNumberHandling.AllowReadingFromString |
  JsonNumberHandling.WriteAsString` on .NET `decimal` properties, normalized by `toDecimalString` in Node) so JSON
  floating-point parsing never loses precision.
- `event_id` is a deterministic RFC 9562 UUID v5 (SHA-1) over `<tenant_slug>:<medusa_event>:<entity_id>` in the fixed
  namespace `5b0e7a3c-2f4d-4c1e-9a6b-8d3f1e2c4b70` (`EventTypes.CommerceEventIdNamespace` / `EVENT_ID_NAMESPACE`). If
  Medusa or a replay tool re-emits the same entity event, it produces the same `event_id` and the control plane drops
  the duplicate.

```json
{
  "event_id": "2c5f9b4a-...",
  "tenant_slug": "bakery-a",
  "type": "commerce.order.placed",
  "occurred_at": "2026-11-28T15:00:00.000Z",
  "payload": {
    "order_id": "order_01...",
    "display_id": 3,
    "email": "buyer@example.test",
    "currency_code": "eur",
    "total": "12.5",
    "customer_id": "cus_01..."
  }
}
```

**Medusa publisher**

- Three Medusa subscribers (`apps/medusa/src/subscribers/order-placed.ts`, `customer-created.ts`,
  `payment-captured.ts`) load entities through `query.graph` and call `publishCommerceEvent` in
  `apps/medusa/src/lib/onebiz-events.ts`. The customer subscriber handles both the workflow event `customer.created`
  and the module event `customer.customer.created` (used by guest checkout), with `customer.created` as the canonical
  name for ID generation.
- `payment.captured` resolves the order ID through Medusa's order–payment-collection link
  (`payment_collection.order.id`). If the entity or linked order is absent, the subscriber logs a warning and returns.
  It waits until Medusa sets `captured_at` at full capture, then publishes the authorized payment amount as a decimal
  string and uses `captured_at` for the event timestamp.
- `onebiz-events.ts` publishes to the durable topic exchange `onebiz.events` using `amqplib` (`2.4.2`) on a confirm
  channel (`createConfirmChannel`) and waits for broker confirmation with a 5-second timeout. The routing key and AMQP
  `type` property are set to the event type, `message_id` (`messageId`) is set to `event_id`, `contentType` is
  `application/json`, and `persistent` is `true`. Mandatory publishing surfaces unroutable messages as failures.
  A confirmation timeout closes the channel and its connection.

**Platform consumer and transactional inbox**

- `OneBiz.Platform` (`PlatformMessaging`) declares the durable queue `platform.commerce` bound to `onebiz.events` with
  pattern `commerce.#`, maps the three AMQP `type` values to CLR records via `RegisterMessageType` (because Medusa
  sends plain JSON with no Wolverine headers), and listens with `ProcessInline()` so RabbitMQ acknowledgments happen
  only after the handler transaction commits.
- `CommerceEventHandlers` delegates to `ICommerceProjection` (`CommerceProjection`), which runs under the
  least-privilege `onebiz_app` role:
  1. Looks up `tenant_id` from the `tenants` catalog by `tenant_slug`.
  2. Sets `TenantContext` **before** starting the transaction: `TenantConnectionInterceptor` writes `app.tenant_id` on
     connection open, and RLS `WITH CHECK` fails closed if this order is not preserved.
  3. Inside the EF Core execution strategy (clearing `ChangeTracker` on each attempt) and one database transaction,
     executes:

     ```sql
     INSERT INTO inbox_events (tenant_id, event_id, type, received_at)
     VALUES (@tenant_id, @event_id, @type, @received_at)
     ON CONFLICT (tenant_id, event_id) DO NOTHING;
     ```

  4. If zero rows are inserted, the event is a duplicate: the transaction commits and the projection is skipped.
     Otherwise the handler updates the read model or stores the pending capture, calls `SaveChangesAsync`, and commits
     both writes atomically.
- The control plane uses its own `inbox_events` table rather than Wolverine's durable inbox because Medusa is not a
  Wolverine publisher and the deduplication row must commit atomically with the projection under `onebiz_app` and RLS.

**Read models, isolation, and read API**

- Migration `CommerceReadModels` adds three tenant-owned tables, all with `ON DELETE CASCADE` to `tenants`:
  - `inbox_events` — PK `(tenant_id, event_id)`, columns `type`, `received_at`.
  - `commerce_orders` — PK `(tenant_id, order_id)`, index on `(tenant_id, placed_at DESC)`, `total` and
    `captured_amount` as `numeric(18,4)`, and `payment_status` stored as `awaiting` or `captured` (a re-emitted
    `order.placed` never downgrades `captured` back to `awaiting`).
  - `commerce_customers` — PK `(tenant_id, customer_id)`, columns `email`, `has_account`, `created_at`, `updated_at`.
- Migration `CommercePendingCaptures` adds `commerce_pending_captures` with `ON DELETE CASCADE` to `tenants`,
  PK `(tenant_id, payment_id)`, index on `(tenant_id, order_id)`, and columns `amount` (`numeric(18,4)`),
  `currency_code`, `captured_at`, and `received_at`.
- All four tables have `ENABLE` and `FORCE ROW LEVEL SECURITY` with the standard `app.tenant_id` `USING`/`WITH CHECK`
  policy ([ADR-003](0003-row-level-security-and-app-role.md)) and matching EF Core query filters in `PlatformDbContext`.
  `onebiz_app` retains DML privileges so the consumer can write inbox and read-model rows under RLS. The existing
  catalog guard test `EveryTenantOwnedTableHasForcedRowLevelSecurity` in `tests/OneBiz.IsolationTests` verifies all
  four tables automatically.
- `CommerceEndpoints` exposes `GET /api/commerce/orders` and `GET /api/commerce/customers`, returning the newest 50
  rows for the active tenant. Both endpoints require the `tenant-admin` role in the active tenant (`TenantAdminFilter`) because
  customer emails are personal data, and are reached from browsers through the gateway's `/api/platform/{**rest}`
  proxy at `/api/platform/commerce/orders` and `/api/platform/commerce/customers`.

**Error handling and verification**

- `UnknownTenantException` (slug missing from `tenants`) moves immediately to `wolverine-dead-letter-queue`
  (`MoveToErrorQueue`) with no retries.
- A `payment.captured` event that arrives before its `order.placed` projection commits a pending capture alongside
  the inbox row. The order projection adds pending amounts to the order's captured amount, keeps the latest capture
  timestamp, and deletes the pending rows in the same transaction. A transaction-scoped lock per tenant and order
  serializes concurrent order and capture handlers.
- Transient database errors (`NpgsqlException`, `DbUpdateException`, `TimeoutException`) retry with cooldown
  (`100 ms`, `500 ms`, `2 s`) before moving the message to `wolverine-dead-letter-queue`.
- Automated tests (`tests/OneBiz.Platform.Tests/CommerceEventTests.cs`) verify projection, tenant isolation, duplicate
  suppression, out-of-order capture recovery, unknown-tenant rejection, plain-JSON alias dispatch, and admin
  authorization. On the running stack, end-to-end verification confirmed that an order placed in `bakery-a`'s store appears in
  `bakery-a`'s read model and never in `bakery-b`'s, payment capture flips `payment_status` to `captured`, replaying
  the same `event_id` (recomputed in Python via `uuid.uuid5`) with a forged payload is dropped, and an unknown tenant
  lands in `wolverine-dead-letter-queue`.

## Consequences

- **No outbox on the Medusa side (accepted risk).** Medusa's default local event bus does not retry failed subscribers,
  so a RabbitMQ outage loses events. Production options are switching Medusa to its Redis event bus (BullMQ retries)
  or running a periodic reconciliation job against the Medusa Admin API that replays missing events—safe because
  deterministic UUID v5 IDs make replays idempotent.
- **Shared broker credentials (accepted risk).** Every store currently connects with the same RabbitMQ user, so a
  compromised store could publish envelopes claiming another tenant's `tenant_slug`. Production requires either one
  broker user per store with RabbitMQ topic permissions scoped to routing keys that include the tenant slug, or
  cryptographically signed envelopes.
- **Effectively-once per `event_id`, no cross-event ordering.** At-least-once delivery combined with the transactional
  inbox ensures each `event_id` is applied at most once. A capture that arrives first waits in
  `commerce_pending_captures` until the order is projected. `inbox_events` grows without bound until a retention job
  is added.
- **Eventual consistency and rebuildable projections.** Medusa remains the source of truth; control-plane orders and
  customers are read-only projections that lag behind store writes and can be rebuilt by replaying events.
- **Guest customers can outlive a failed cart workflow.** Medusa's cart workflow step `findOrCreateCustomerStep`
  creates guest customers through the Customer module, which publishes `customer.customer.created` immediately. If the
  cart workflow later fails, its compensation deletes the guest, but the control plane keeps the projected customer
  because customer deletion events are not projected yet. Future work: project `customer.deleted` /
  `customer.customer.deleted`, or reconcile against the Admin API.
- **Self-service signup tenants emit no events yet.** Tenants created through signup
  ([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md)) still have no Medusa store
  ([ADR-007](0007-commerce-store-per-tenant.md)), so they produce no commerce events until dynamic store provisioning
  exists.

## Alternatives considered

- **Polling the Medusa Admin API from the Platform.** Simpler on the Medusa side with no broker dependency, but
  introduces polling latency and scales poorly across N tenant stores. Rejected.
- **Custom Medusa event-bus module backed by RabbitMQ.** Streams Medusa's internal bus directly over RabbitMQ, but
  replaces Medusa internals and creates ongoing maintenance burden across Medusa upgrades. Rejected.
- **Reading store databases directly or CDC (Debezium).** Avoids subscriber code on the Medusa side, but couples the
  control plane to Medusa's internal schema and requires database credentials or replication slots on every tenant
  store database. Rejected.
- **Wolverine's built-in durable inbox keyed by `message_id`.** Ties the deduplication window to Wolverine envelope
  retention rather than the projection transaction, is designed around Wolverine publishers rather than an external
  Node.js publisher, and still requires resolving the tenant and setting the RLS context before projection writes.
  Rejected.
- **Carrying `tenant_id` (UUID) in the event envelope.** Avoids a catalog lookup per message on the Platform, but
  requires pushing control-plane tenant UUIDs into every store's environment configuration instead of reusing the
  `ONEBIZ_TENANT_SLUG` already configured by the AppHost. Rejected.
