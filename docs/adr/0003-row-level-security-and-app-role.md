# ADR-003: Row-level security and a least-privilege application role

- **Status:** accepted
- **Date:** 2026-11-28

## Context

[ADR-002](0002-tenant-isolation-models.md) puts the control plane in the Pool model: one PostgreSQL database,
tenant data tagged with `tenant_id`. The weakness of Pool is that isolation depends on every query being correct.
A forgotten `WHERE`, a raw SQL string or an `IgnoreQueryFilters()` call in application code would expose one
tenant's rows to another. A bug in the application must not be enough to leak tenant data.

Two details of PostgreSQL make the obvious setup unsafe:

- The role that owns a table bypasses row-level security unless the table is `FORCE`d, and a role created by the
  migration tooling usually owns everything.
- Referential actions (`ON DELETE CASCADE`) run without row-level security. A table without a policy can therefore
  be used to reach rows in a table that has one.

## Decision

The database enforces tenant isolation. The application is one line of defence, not the only one.

**Roles**

- Migrations run as the database owner in a separate process (`OneBiz.MigrationService`). API instances never
  migrate on startup.
- The API connects as `onebiz_app`: `NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS`, not a table owner, no DDL.
- The role is created `NOLOGIN` by the `RowLevelSecurity` migration, so no secret lives in a migration. The
  migration service enables login with a password from configuration (`PlatformDb:AppRolePassword`) after
  migrating. The AppHost holds one password parameter and builds two connection strings: owner for the migration
  service, `onebiz_app` for the platform. The platform starts only after the migration service has completed.
  In production the login would be managed by infrastructure code or a DBA instead.

**Policies**

- Every tenant-owned table has `ENABLE` and `FORCE ROW LEVEL SECURITY` and one policy with both `USING` and
  `WITH CHECK`: `tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid`. `WITH CHECK` stops a tenant
  from inserting a row for another tenant or moving a row to one.
- `NULLIF` matters: after a connection reset the setting is an empty string rather than missing, and `''::uuid`
  would throw. Empty means "no tenant", and a policy that compares to NULL matches nothing (fail closed).
- `GRANT` gives the role DML on the public schema (and default privileges for future tables). Reference data is
  read-only (`plans`), and migration bookkeeping is invisible (`__ef_migrations_history`).
- The `tenants` catalog is read-only for the role (`LockTenantCatalog`). The table has no RLS, and the
  `ON DELETE CASCADE` into `subscriptions` would bypass the subscription policy, so a request scoped to tenant A
  could otherwise delete tenant B. Tenants are created with owner rights, never by a tenant-scoped request.

**Application side**

- `TenantConnectionInterceptor` runs `set_config('app.tenant_id', @tenant_id, false)` every time EF Core opens a
  connection. Without a current tenant it writes an empty string, so a pooled connection that served another tenant
  cannot carry the old value over.
- An EF Core global query filter on tenant-owned entities (`TenantId == CurrentTenantId`) is the first line: it
  produces the right SQL and is cheap to reason about. RLS is the second line and also covers raw SQL and
  `IgnoreQueryFilters()`.

**Tests** (`tests/OneBiz.IsolationTests`, real PostgreSQL) connect as `onebiz_app` and check, with direct SQL, that:
no tenant means no rows; a tenant sees only its rows without a `WHERE`; inserting or moving a row to another tenant
is rejected; EF Core without filters and with raw SQL is still isolated; the role cannot change reference data,
the tenant catalog or the schema; and `EveryTenantOwnedTableHasForcedRowLevelSecurity` fails when a table with
`tenant_id` lacks forced RLS.

## Consequences

- Defense in depth: a missing filter in application code returns no rows instead of another tenant's rows.
  The guarantee can be tested directly with SQL, without going through the application.
- Every new tenant-owned table needs a policy, a grant review and an isolation test. The catalog test makes
  forgetting this a build failure, not a review comment.
- The setting is session-scoped, so it is correct only if it is set on every open. Pooled connections are reused
  across requests, and the interceptor must overwrite the value each time. A code path that opens a connection
  outside the interceptor would see no tenant (no rows), not the wrong tenant.
- Tenant provisioning (creating a tenant row) cannot run as `onebiz_app`. It needs a separate privileged path,
  planned for a later phase together with the provisioning workflow from ADR-002.
- Background work with no tenant context sees no tenant data until it sets a tenant explicitly.

## Alternatives considered

- **Query filters only.** Cheapest, but one raw SQL query or one `IgnoreQueryFilters()` leaks tenants, and the
  guarantee cannot be tested below the application. Kept as a convenience layer, rejected as the control.
- **Schema per tenant (Bridge).** Strong separation, but migrations run once per tenant, the number of schemas
  grows with tenants, and EF Core needs per-tenant model caching. Too heavy for small control-plane data.
- **Database per tenant for the control plane (Silo).** The strongest isolation, and the most operations: connection
  management, migrations and cross-tenant admin queries all become fan-out problems. Silo is used where the
  third-party commerce engine forces it (ADR-002), not for our own code.
- **`SET LOCAL` per transaction instead of per connection.** Safer against leaks, since PostgreSQL clears the
  value at commit or rollback. It requires every database access to run in an explicit transaction, including
  plain reads, and that adds round trips (`BEGIN`/`COMMIT`) and weakens EF Core's default connection handling.
  We chose a session-level setting written on every connection open, which keeps ordinary EF usage unchanged. The
  price is that correctness depends on the interceptor always running and on fail-closed handling of the empty
  value. If a stricter guarantee is needed, the interceptor can move to a per-transaction model without changing
  policies.
