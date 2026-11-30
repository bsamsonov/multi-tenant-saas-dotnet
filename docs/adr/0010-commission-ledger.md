# ADR-010: Commission ledger

- **Status:** accepted
- **Date:** 2026-11-28

## Context

OneBiz charges tenants a plan-dependent transaction fee on captured commerce payments alongside a monthly subscription
price (`PlanCatalog` in `src/OneBiz.Platform.Data/PlanCatalog.cs`): `free` 2.0 %, `growth` 1.0 %, `pro` 0.5 %,
`business` 0.3 %, and `enterprise` 0 %. Each tenant operates an isolated Medusa store
([ADR-007](0007-commerce-store-per-tenant.md)) that publishes `commerce.payment.captured` events into the pooled
control plane ([ADR-008](0008-commerce-events-into-the-control-plane.md)).

Transaction fees must be calculated and stored in the control plane rather than in Medusa: a store does not know which
plan its tenant subscribes to, and the platform must own its own revenue records. Because the control plane already
keeps tenant subscription history (`subscriptions.started_at` and `subscriptions.ended_at`) and consumes payment
capture events inside a transactional inbox, it can build an auditable commission ledger and serve monthly billing
statements to tenant administrators.

## Decision

Compute and append per-capture commission entries inside `OneBiz.Platform` as part of the `commerce.payment.captured`
projection transaction, snapshotting the historical plan rate onto an append-only, RLS-protected ledger table.

**Control-plane fee computation and per-capture entries**

- Fees are computed in `OneBiz.Platform` (`CommissionLedger` in `src/OneBiz.Platform/Billing/CommissionLedger.cs`) from
  `commerce.payment.captured` events (`CommercePaymentCaptured`) using the fee percentage stored on `plans`
  (`Plan.TransactionFeePercent`, seeded from `PlanCatalog`: `free` 2.0 %, `growth` 1.0 %, `pro` 0.5 %, `business` 0.3 %,
  `enterprise` 0 %).
- Each capture event produces one `commission_entries` row (`CommissionEntry` in
  `src/OneBiz.Platform.Data/Entities/CommissionEntry.cs`, mapped by `CommissionEntryConfiguration` in
  `src/OneBiz.Platform.Data/Configurations/CommissionEntryConfiguration.cs`). Medusa sends one event per capture, so
  partial captures of the same payment produce several rows sharing `payment_id`, each keyed to its own
  `source_event_id`.
- A unique index on `(tenant_id, source_event_id)` (`ix_commission_entries_tenant_id_source_event_id`) guards against
  duplicate recording on top of `inbox_events` deduplication
  ([ADR-008](0008-commerce-events-into-the-control-plane.md)).

**Atomic recording inside the commerce projection**

- `CommerceProjection.HandleAsync(CommercePaymentCaptured, ...)`
  (`src/OneBiz.Platform/Commerce/CommerceProjection.cs`) invokes `ICommissionLedger.RecordAsync` inside its existing EF
  Core execution strategy and database transaction.
- `CommissionLedger.RecordAsync` stages the `CommissionEntry` on `PlatformDbContext.CommissionEntries` without calling
  `SaveChangesAsync`; `CommerceProjection.ApplyAsync` calls `SaveChangesAsync` and commits the transaction once. The
  `inbox_events` insert, the `commerce_orders` update (or `commerce_pending_captures` insert), and the
  `commission_entries` insert therefore succeed or roll back atomically.
- Commission belongs to the capture event itself: a capture is billed even when its `commerce.order.placed` event has
  not been projected yet (the pending-capture path). When the order arrives later and drains
  `commerce_pending_captures`, no second commission entry is recorded.

**Historical rate snapshot and error handling**

- To rate a capture, `CommissionLedger` looks up the subscription in effect at `payload.CapturedAt`:
  `tenant_id = @tenant_id`, `started_at <= captured_at`, and `ended_at IS NULL OR ended_at > captured_at`, ordered by
  `started_at DESC`.
- Both `plan_code` and `rate_percent` are stored on the `CommissionEntry` row. Changing a tenant's plan ends the active
  subscription with `ended_at` and starts a new row (`SubscriptionEndpoints`), so plan changes never rewrite historical
  entries and a late-arriving capture is still rated by the plan active at its `captured_at`.
- If a capture's `captured_at` predates the tenant's earliest subscription row (store clock skew), `CommissionLedger`
  falls back to the tenant's earliest subscription (lowest `started_at`, then `id`). The fallback is deterministic: the
  fee never depends on when the event is delivered.
- `PlanChangeLock` (`src/OneBiz.Platform/Billing/PlanChangeLock.cs`) serializes the rate lookup with plan changes: a
  per-tenant transaction-scoped advisory lock, shared for plan changes and exclusive for ledger lookups. If the ledger
  wins, the plan change takes a later timestamp, so the capture belongs to the old plan; if the plan change wins, the
  ledger waits for its commit and reads the committed history. Without it, a capture processed while a plan change was
  still uncommitted under `READ COMMITTED` would keep the old rate forever.
- If the tenant has no subscription at all, `CommissionLedger` throws `MissingSubscriptionException`.
  `PlatformMessaging` (`src/OneBiz.Platform/Messaging/PlatformMessaging.cs`) routes `MissingSubscriptionException`
  directly to the Wolverine error queue (`MoveToErrorQueue`) with no retries, matching `UnknownTenantException`
  ([ADR-008](0008-commerce-events-into-the-control-plane.md)). Because the exception aborts `ApplyAsync` before commit,
  nothing is written to `inbox_events`, `commerce_pending_captures`, or `commission_entries`.

**Rounding, precision, and billing periods**

- Captured amounts arrive in major currency units. Each entry's commission is rounded individually to two decimal
  places with `MidpointRounding.AwayFromZero`:

  ```csharp
  Math.Round(payload.Amount * planRate.TransactionFeePercent / 100m, 2, MidpointRounding.AwayFromZero)
  ```

- `captured_amount` and `commission_amount` are stored as `numeric(19,4)` and `rate_percent` as `numeric(5,2)`.
  Statement totals sum the stored `commission_amount` values rather than re-rounding the summed capture volume, so the
  statement always reconciles with the ledger rows.
- `period` is stored as a PostgreSQL `date` set to the first day of the UTC calendar month of `captured_at`
  (`new DateOnly(capturedUtc.Year, capturedUtc.Month, 1)`), indexed by `(tenant_id, period)`
  (`ix_commission_entries_tenant_id_period`).

**Schema, isolation, and append-only privileges**

- Migration `CommissionLedger` (`src/OneBiz.Platform.Data/Migrations/20261128183518_CommissionLedger.cs`) creates
  `commission_entries` with UUID v7 primary key `id`, `tenant_id` (`ON DELETE CASCADE` to `tenants`), `source_event_id`,
  `payment_id`, `order_id`, `currency_code`, `captured_amount`, `plan_code`, `rate_percent`, `commission_amount`,
  `period`, `captured_at`, and `recorded_at`.
- Like every tenant-owned table ([ADR-003](0003-row-level-security-and-app-role.md)), `commission_entries` has
  `ENABLE` and `FORCE ROW LEVEL SECURITY` with the standard `app.tenant_id` `tenant_isolation` policy and a matching
  EF Core query filter in `PlatformDbContext`.
- To enforce append-only semantics at the database level, the migration revokes mutation privileges from the runtime
  role:

  ```sql
  REVOKE UPDATE, DELETE ON commission_entries FROM onebiz_app;
  ```

  `onebiz_app` can only `SELECT` and `INSERT` under RLS; any future correction must be appended as a compensating
  entry.

**Billing statement API**

- `BillingEndpoints` (`src/OneBiz.Platform/Endpoints/BillingEndpoints.cs`) exposes
  `GET /api/billing/statement?period=YYYY-MM` inside the tenant-scoped API group (`TenantResolutionFilter`) with the
  `tenant-admin` authorization policy (`RealmRoles.TenantAdmin`), reachable from browsers through the gateway's
  `/api/platform/{**rest}` proxy at `/api/platform/billing/statement`.
- Omitting `period` defaults to the current UTC calendar month (`TimeProvider`). An invalid `period` (anything other
  than `YYYY-MM` with year `>= 1` and month `01`–`12`) returns `400 Bad Request` (`application/problem+json` validation
  problem).
- `BillingStatementResponse` returns the requested `period` (`YYYY-MM`), the current `Active` subscription's
  `planCode` and `monthlyPrice` (`BillingSubscriptionSummary`), per-currency totals ordered by `currencyCode`
  (`CurrencyCommissionSummary`: `capturedTotal`, `commissionTotal`, and `entries` count for the UTC calendar month),
  and the latest 50 `CommissionEntryItem` rows ordered by `captured_at DESC, id DESC`.
- The three reads (plan, totals, entries) run in one `REPEATABLE READ` transaction inside the execution strategy, so
  a capture committing in between cannot produce entries without matching totals.

**Verification**

- `tests/OneBiz.Platform.Tests/CommissionLedgerTests.cs` covers `MidpointRounding.AwayFromZero` rounding, duplicate
  event suppression versus separate entries for partial captures of one payment, out-of-order captures arriving before
  `commerce.order.placed`, historical rate preservation across plan changes including late captures, fallback to the
  earliest subscription when a capture predates the first subscription row, atomic rollback with
  `MissingSubscriptionException` when no subscription exists, UTC month boundaries and per-currency statement grouping
  reconciling with rounded entries, `400` validation problems on malformed periods, `403` for non-admin callers, and
  tenant isolation across statements.
- `tests/OneBiz.IsolationTests/RowLevelSecurityTests.cs` verifies forced RLS (including the catalog guard
  `EveryTenantOwnedTableHasForcedRowLevelSecurity`), cross-tenant read and insert isolation
  (`CommissionEntriesAreIsolatedByTenantAndCrossTenantInsertsAreRejected`), and that `onebiz_app` receives PostgreSQL
  `42501` (`insufficient_privilege`) on both `UPDATE` and `DELETE`
  (`ApplicationRoleCannotUpdateOrDeleteCommissionEntries`).

## Consequences

- **Control-plane revenue ownership and reconciliation (positive).** The platform computes and stores its own fees
  using snapshotted plan rates and append-only database permissions; statement totals sum stored entries, so statements
  always reconcile with the ledger.
- **Atomic billing with out-of-order resilience (positive).** Staging ledger entries inside `CommerceProjection`'s
  transaction prevents double-billing or missed fees relative to `inbox_events` and bills captures even before the
  order row is projected.
- **Accurate historical rating across plan changes (positive).** Querying subscription history (`started_at`,
  `ended_at`) keeps historical entries intact across upgrades or downgrades and rates delayed events under the plan
  in effect when captured.
- **Unpaginated entry preview and unbounded table growth (negative).** `GET /api/billing/statement` returns at most 50
  individual entries per period (while `commissions` aggregates the full month), and append-only `commission_entries`
  grows without archiving or retention.
- **Two-decimal rounding for all currencies (accepted risk).** Zero-decimal currencies (such as `JPY`) and
  three-decimal currencies (such as `KWD`) are rounded to two decimal places rather than their currency-specific minor
  units.
- **No refunds or chargebacks yet (accepted risk).** No commerce event exists for refunds or chargebacks yet, so
  reversed payments do not generate compensating entries.
- **No currency conversion (accepted risk).** Statements report totals per `currency_code` with no FX conversion into a
  single combined invoice total.
- **No invoice document or period closing (accepted risk).** Periods are not closed or frozen into an issued invoice
  document, so a late-arriving capture can still land in a past UTC month and change its totals.
- **No subscription fee proration (accepted risk).** The statement reports the current active plan's full monthly
  price without prorating mid-month plan changes.
- **Captures of one tenant are rated one at a time (negative).** The exclusive ledger side of `PlanChangeLock`
  serializes commission recording per tenant. Acceptable for the MVP volume; a busier tenant would move to a
  shared-lock reader with an exclusive plan change and a different arbitration of concurrent plan changes.
- **Store identity is not verified (accepted risk, inherited from ADR-008).** Stores share one broker user and the
  handler trusts the `tenant_slug` in the message, so a compromised store could put commissions on another tenant's
  statement. Per-store broker credentials bound to the tenant are the fix before production.
- **Dependency on the store's clock for `captured_at` (accepted risk).** Both subscription-window lookup and UTC
  billing period come from `captured_at` emitted by the tenant's Medusa store.

## Alternatives considered

- **Compute fees at read time from `commerce_orders`.** Avoids a dedicated ledger table, but has no history of the rate
  in effect at capture time and loses captures whose order row has not been projected yet. Rejected.
- **Rate captures by the current plan at processing time.** Avoids querying subscription history, but bills a delayed
  or replayed event at the wrong rate if the tenant changed plans in the meantime. Rejected.
- **A separate Wolverine handler with its own transaction.** Decouples billing from `CommerceProjection`, but requires
  a second inbox or cross-handler ordering and loses atomicity between inbox deduplication, order projection, and
  commission recording. Rejected.
- **Compute fees inside Medusa.** Keeps fee calculation next to payment capture, but Medusa stores do not know tenant
  plans and are tenant-controlled rather than an authoritative control-plane revenue record. Rejected.
- **A double-entry accounting ledger.** Models debits, credits, and settlements explicitly, but is overkill for the MVP;
  the append-only `commission_entries` table can grow into a double-entry model later. Rejected.
