# ADR-002: Tenant isolation models

- **Status:** accepted
- **Date:** 2026-11-28

## Context

There are three standard isolation models for multi-tenant SaaS:

- **Pool:** shared database and schema, rows tagged with `tenant_id`. Cheapest, densest, weakest blast radius.
- **Bridge:** shared application instance, separate schema or database per tenant.
- **Silo:** dedicated instance (and database) per tenant. Strongest isolation, highest cost per tenant.

One model for everything is either too expensive (Silo) or too risky for components we do not control (Pool).

## Decision

Pick the model per component, based on who owns the code and how strong the isolation guarantees are.

| Component | Model | How |
|---|---|---|
| Platform (control plane) | **Pool** | One PostgreSQL database. Every tenant table has `tenant_id` and a Row-Level Security policy. A tenant-scoped `DbContext` sets `app.tenant_id` per connection. EF Core global query filters are a second line of defence. |
| Website builder (Orchard Core) | **Bridge** | One Orchard Core process with its built-in tenants, each with its own database/table prefix. |
| Commerce (Medusa) | **Silo** | One container and one database per tenant. Medusa has no native multi-tenancy, so we do not try to add it. |

Rules for the Pool model:

- Application code never connects as a role that bypasses RLS (`BYPASSRLS` / table owner) outside migrations.
- Every new tenant table ships with an RLS policy and an isolation test in `tests/OneBiz.IsolationTests`
  that proves tenant B cannot read or write tenant A's rows.
- `tenant_id` comes from the validated token at the gateway, never from a request body or query string.

## Consequences

- Silo for commerce costs one container per tenant. Fine for a demo with two tenants, and it mirrors
  per-customer installations. At scale, a premium plan would keep Silo and lower plans would move to a pooled
  commerce engine.
- Provisioning becomes a real workflow (create database, start container, register routes), handled by the
  Platform with idempotent steps.
- Pool relies on correct RLS setup, which is why isolation tests are mandatory, not optional.
