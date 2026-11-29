# ADR-011: Owner notifications

- **Status:** accepted
- **Date:** 2026-11-28

## Context

Each tenant runs an isolated Medusa store ([ADR-007](0007-commerce-store-per-tenant.md)) that publishes
`commerce.order.placed` events into the pooled control plane, where `CommerceProjection` projects them into
`commerce_orders` inside a transactional inbox ([ADR-008](0008-commerce-events-into-the-control-plane.md)). Store
owners need an email whenever a new order is placed in their store.

Sending mail from the control plane raises three constraints:

- Notification delivery must not block or destabilize the RabbitMQ commerce consumer, and an email must never be
  scheduled for an order projection that rolls back.
- The owner's notification address is personal data. Under [ADR-003](0003-row-level-security-and-app-role.md), the
  least-privilege `onebiz_app` role can read every row in the `tenants` catalog (which has no row-level security), so
  personal data cannot be placed on `tenants`.
- `OneBiz.Platform` already uses Wolverine's PostgreSQL transactional outbox ([ADR-005](0005-integration-events-with-a-transactional-outbox.md))
  and `DbContextOutbox<PlatformDbContext>` in `SignupEndpoints` and `SubscriptionEndpoints` to bind message publishing
  to EF Core transactions.

## Decision

Enqueue a platform-internal `OrderPlacedNotification` command through Wolverine's transactional outbox inside
`CommerceProjection`'s database transaction when an order is inserted for the first time, deliver it via a durable
local queue and MailKit SMTP, and store each tenant's owner address in a dedicated RLS-protected table.

**Transactional outbox inside the commerce projection**

- `CommerceProjection.HandleAsync(CommerceOrderPlaced, ...)` (`src/OneBiz.Platform/Commerce/CommerceProjection.cs`)
  publishes `OrderPlacedNotification(TenantId, TenantSlug, OrderId)`
  (`src/OneBiz.Platform/Notifications/OrderPlacedNotification.cs`) only when `commerce_orders` does not yet contain a
  row for `(tenant_id, order_id)` (`isNewOrder`). Duplicate events dropped by `inbox_events` and replay updates to an
  existing order row do not enqueue mail.
- `OrderPlacedNotification` is a platform-internal record (public so Wolverine can compile generated handlers in a
  separate assembly, but not part of `OneBiz.Contracts`). It carries only identifiers (`TenantId`, `TenantSlug`,
  `OrderId`), keeping personal data out of the un-RLS'd `wolverine` envelope tables
  ([ADR-005](0005-integration-events-with-a-transactional-outbox.md)).
- `CommerceProjection.ApplyAsync` enrolls `DbContextOutbox<PlatformDbContext>` lazily per EF Core execution-strategy
  attempt, following the same `DbContextOutbox` pattern as `SignupEndpoints`
  (`src/OneBiz.Platform/Endpoints/SignupEndpoints.cs`) and `SubscriptionEndpoints`
  (`src/OneBiz.Platform/Endpoints/SubscriptionEndpoints.cs`). The `inbox_events` insert, `commerce_orders` insert,
  pending-capture drain, and Wolverine envelope insert commit atomically in `SaveChangesAsync` and `CommitAsync`.
- `outbox.FlushOutgoingMessagesAsync()` runs after the transaction commits and outside the retry strategy. A flush
  failure is logged (`LogOutboxFlushFailed`) and swallowed rather than replaying or failing the committed projection;
  the envelope remains in durable PostgreSQL storage for Wolverine's durability recovery.
- `outbox` is cleared only once an attempt owns the event (`inserted > 0` on `inbox_events`), proving earlier attempts
  rolled back. If a commit succeeds but its acknowledgment is lost and the execution strategy retries, the retry sees
  `inserted == 0`, commits, and preserves the earlier attempt's `outbox` so the post-commit flush still runs. A
  possible duplicate send is accepted under at-least-once delivery.

**Durable local queue, handler, and SMTP delivery**

- `PlatformMessaging` (`src/OneBiz.Platform/Messaging/PlatformMessaging.cs`) routes `OrderPlacedNotification` to a
  durable local queue:

  ```csharp
  options.PublishMessage<OrderPlacedNotification>()
      .ToLocalQueue("order-notifications")
      .UseDurableInbox();
  ```

- `OrderPlacedNotificationHandler` (`src/OneBiz.Platform/Notifications/OrderPlacedNotificationHandler.cs`, marked
  `[WolverineHandler]`) delegates to the scoped `IOrderPlacedNotificationService` (`OrderPlacedNotificationService`),
  resolved from the message's DI scope (`ServiceLocationPolicy.AlwaysAllowed`) so `TenantContext` and
  `NotificationOptions` remain internal.
- `OrderPlacedNotificationService.HandleAsync` calls `tenantContext.Set(message.TenantSlug, message.TenantId)` before
  opening any database connection so `TenantConnectionInterceptor` writes `app.tenant_id` and forced RLS restricts the
  subsequent reads to that tenant.
- The service reads `Name` from `tenants`, `Email` from `tenant_notification_settings`, and the order fields from
  `commerce_orders`. If the tenant has no notification email (or is missing), it logs (`LogMissingNotificationEmail`)
  and returns without error; if the order row is missing, it logs a warning (`LogOrderNotFound`) and returns.
- Mail delivery goes through `IOwnerMailer` (`src/OneBiz.Platform/Notifications/IOwnerMailer.cs`), implemented by
  `MailKitOwnerMailer` (`src/OneBiz.Platform/Notifications/MailKitOwnerMailer.cs`) and registered via
  `NotificationServices.AddOrderNotifications` (`src/OneBiz.Platform/Notifications/NotificationServices.cs`).
- `MailKitOwnerMailer` reads the `mailpit` connection string (`Endpoint=smtp://...` or `smtp://...`, default port 25;
  provisioned in development by `builder.AddMailPit("mailpit")` in `src/OneBiz.AppHost/AppHost.cs`) and sends plain
  SMTP (`SecureSocketOptions.None`, unauthenticated in dev) with MailKit/MimeKit.
- `PlatformMessaging` retries `SmtpCommandException`, `SmtpProtocolException`, `IOException`, and `SocketException` with
  cooldowns of `1 s`, `5 s`, and `30 s`, then moves exhausted messages to Wolverine's error queue (`MoveToErrorQueue`).
- Delivery is at-least-once: if the process crashes after SMTP accepts the message but before the durable local queue
  acknowledges it, Wolverine replays the handler. Each mail sets a deterministic RFC 5322 `Message-Id`:

  ```text
  <order-{orderId}.{tenantSlug}@onebiz.test>
  ```

  so mail clients can collapse duplicate deliveries.

**Owner notification address and tenant isolation**

- Migration `TenantNotificationSettings`
  (`src/OneBiz.Platform.Data/Migrations/20261128202238_TenantNotificationSettings.cs`) creates
  `tenant_notification_settings` (`TenantNotificationSettings` in
  `src/OneBiz.Platform.Data/Entities/TenantNotificationSettings.cs`, mapped by `TenantNotificationSettingsConfiguration`
  in `src/OneBiz.Platform.Data/Configurations/TenantNotificationSettingsConfiguration.cs`): one row per tenant with PK
  `tenant_id` (`ON DELETE CASCADE` to `tenants`), `email` (`character varying(320)`, non-null), and `updated_at`
  (`timestamp with time zone`).
- Like every tenant-owned table ([ADR-003](0003-row-level-security-and-app-role.md)), `tenant_notification_settings`
  has `ENABLE` and `FORCE ROW LEVEL SECURITY` with the standard `tenant_isolation` `USING`/`WITH CHECK` policy on
  `app.tenant_id` and a matching EF Core global query filter in `PlatformDbContext`
  (`src/OneBiz.Platform.Data/PlatformDbContext.cs`). Storing the address here instead of on `tenants` ensures
  `onebiz_app` can only read the current tenant's address.
- The migration extends `provision_tenant(p_id, p_slug, p_name, p_plan_code, p_created_at, p_notification_email DEFAULT
  NULL)` (`SECURITY DEFINER`) to validate `p_notification_email` (trimmed, 1–320 characters, no control characters) and
  insert into `tenant_notification_settings` after `set_config('app.tenant_id', p_id::text, true)` when an email is
  provided.
- At self-service signup ([ADR-006](0006-tenant-signup-across-keycloak-and-postgres.md)), `SignupEndpoints`
  (`src/OneBiz.Platform/Endpoints/SignupEndpoints.cs`) extracts the caller's `email` claim only when `email_verified`
  is `"true"` (`VerifiedEmail`). If the claim is absent or unverified, `p_notification_email` is `NULL`, no settings
  row is created, and order notifications are skipped and logged.
- `DevDataSeeder` (`src/OneBiz.Platform.Data/DevDataSeeder.cs`) seeds `alice@onebiz.test` for `bakery-a` and `bakery-b`
  and idempotently backfills existing dev tenants that lack a `tenant_notification_settings` row without overwriting an
  existing address.
- Storing the address in the platform rather than looking it up in Keycloak at send time keeps the identity provider
  off the notification hot path, makes tests deterministic, and lets owners change their notification address later
  without changing IdP organization membership.

**Mail content and configuration**

- `NotificationOptions` (`src/OneBiz.Platform/Notifications/NotificationOptions.cs`, configuration section
  `Notifications`, validated on startup by `NotificationOptionsValidator`) configures:
  - `Notifications:From` (default `OneBiz <no-reply@onebiz.test>`, validated with `MailboxAddress.TryParse`).
  - `Notifications:AppBaseUrl` (default `https://localhost:7008`, validated as an absolute HTTP/HTTPS URI).
- Each email is plain text with:
  - Subject: `New order #{displayId} in {tenant name}`
  - Body: store name, order `#{displayId}`, total and upper-case currency formatted with invariant culture to two
    decimal places (`{Total:F2} {CURRENCY}`), customer email or `"guest"` when absent, UTC `placed_at`
    (`yyyy-MM-dd'T'HH:mm:ss'Z'`), and an order link
    `{Notifications:AppBaseUrl}/open/{tenantSlug}/orders/{id}` (both segments URL-escaped).

**Verification**

- `tests/OneBiz.Platform.Tests/OrderNotificationTests.cs` (using `FakeOwnerMailer` in `PlatformApiFactory`) verifies
  new-order email fields and deterministic `Message-Id`, `"guest"` fallback, suppression of duplicate events and
  existing-order replay updates, lost commit acknowledgment recovery, rollback discarding the stored envelope, silent
  skip when no notification email is configured, cross-tenant RLS isolation in the handler, idempotent `DevDataSeeder`
  backfill without overwriting custom addresses, and `MailKitOwnerMailer` RFC 5322 message building and `mailpit`
  endpoint parsing.
- `tests/OneBiz.Platform.Tests/SignupTests.cs` verifies that signup stores a verified `email` claim in
  `tenant_notification_settings` (`SignUpStoresVerifiedEmailAsNotificationEmail`) and omits the row when
  `email_verified` is false (`SignUpStoresNoNotificationSettingsWhenEmailIsNotVerified`).
- `tests/OneBiz.IsolationTests/RowLevelSecurityTests.cs` verifies forced RLS
  (`EveryTenantOwnedTableHasForcedRowLevelSecurity`) and tenant isolation / cross-tenant write rejection on
  `tenant_notification_settings` (`TenantNotificationSettingsAreIsolatedByTenantAndCrossTenantWritesAreRejected`).

## Consequences

- **Decoupled, atomic notification scheduling (positive).** Writing `OrderPlacedNotification` through
  `DbContextOutbox<PlatformDbContext>` inside `CommerceProjection`'s transaction guarantees that mail is enqueued if
  and only if a new `commerce_orders` row commits, while isolating RabbitMQ event projection from SMTP latency and
  outages.
- **Tenant-isolated PII with no IdP call on send (positive).** Keeping the owner address in RLS-protected
  `tenant_notification_settings` prevents cross-tenant reads under `onebiz_app`, avoids runtime Keycloak calls, keeps
  tests deterministic, and supports future owner-managed address changes.
- **Minimal operational footprint (positive).** Reusing Wolverine's durable local queue and existing `DbContextOutbox`
  pattern avoids introducing a separate notification service for a single MVP email type.
- **Order link opens in the gateway session's active tenant (accepted risk).** The link
  `{Notifications:AppBaseUrl}/apps/commerce/app/orders/{id}` resolves against whichever store is currently selected in
  the browser's gateway session: a user who belongs to several tenants and has another tenant selected lands in the
  wrong store (order not found). A deep link that switches tenants after a membership check belongs to the shell
  (phase 6); the email names the store so the owner knows which tenant to select. Update (phase 6): the link now opens a
  shell route that switches to the order's tenant after a membership check and a confirmation click.
- **Possible duplicate emails (accepted risk).** At-least-once delivery—including replays after a crash between SMTP
  acceptance and queue acknowledgment, or a post-commit retry after a lost database acknowledgment—can deliver the same
  notification more than once. The deterministic `Message-Id` lets mail clients collapse duplicates.
- **Delayed delivery on post-commit flush failure (negative).** Because `FlushOutgoingMessagesAsync()` runs outside the
  retry strategy and logs failures without failing the projection, a failed flush delays delivery until Wolverine's
  durability recovery picks the stored envelope up.
- **Minimal notification feature set (accepted risk).** There are no per-owner notification preferences, templates,
  localisation, or HTML emails; only one recipient address per tenant; and no bounce handling.
- **No operator UI for the error queue (negative).** A notification that fails all SMTP retries (`1 s`, `5 s`, `30 s`)
  remains in Wolverine's error queue without an operator UI to inspect or replay it yet.
- **Plain unauthenticated SMTP in development (accepted risk).** `MailKitOwnerMailer` connects with
  `SecureSocketOptions.None` and no authentication to the Aspire-provisioned MailPit endpoint in development; TLS and
  SMTP authentication are not implemented yet.

## Alternatives considered

- **Send SMTP directly inside `CommerceProjection`.** Couples commerce event processing to the mail server: a slow or
  failing SMTP server blocks or retries the projection consumer, and an email could be sent for a projection
  transaction that later rolls back. Rejected.
- **Publish to RabbitMQ and run a separate notification service.** Adds an extra deployable service for one email type
  in the MVP. Because `OrderPlacedNotification` already uses Wolverine's transactional outbox, delivery can be moved to
  RabbitMQ later by changing the routing rule in `PlatformMessaging`. Rejected for now.
- **Use Medusa's own notification module.** Requires per-store configuration and takes control over the owner address
  and plan-aware features away from the control plane. Rejected.
- **Look up the owner address in Keycloak at send time.** Avoids storing the email in the platform database, but adds
  an IdP call to the send hot path, hurts test determinism, and prevents owners from changing their notification address
  without changing IdP membership. Rejected.
- **Keep the notification address as a column on `tenants`.** Avoids a new table, but `tenants` has no RLS and is
  readable across all tenants by `onebiz_app` ([ADR-003](0003-row-level-security-and-app-role.md)), exposing personal
  data cross-tenant. Rejected.
