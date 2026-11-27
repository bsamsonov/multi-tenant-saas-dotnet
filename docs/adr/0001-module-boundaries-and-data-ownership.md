# ADR-001: Module boundaries and data ownership

- **Status:** accepted
- **Date:** 2026-11-28

## Context

OneBiz combines a .NET control plane with two third-party applications (a commerce engine and a website builder).
Each of them has its own database and its own idea of "customer", "user" and "product". Without a clear owner per
entity we get dual writes, sync bugs and unclear consistency.

## Decision

Every entity has exactly one owner (source of truth). Other modules hold read models fed by integration events,
or call the owner's API. No module writes to another module's database.

| Entity | Owner | Who else reads it |
|---|---|---|
| Tenant, Plan, Subscription, Entitlement | Platform | Gateway (cache), Keycloak (claims) |
| User identity, credentials, organizations | Keycloak | All modules via OIDC tokens |
| Role inside a tenant | Platform | Commerce / website builder via JIT provisioning |
| Product, Order, Payment | Commerce (Medusa) | Platform (reporting read model), storefront (Store API) |
| Shop customer | Commerce (Medusa) | Platform Customer 360 (profile and timeline built from events) |
| Page, content | Website builder (Orchard Core) | none |
| Commission ledger, invoice | Platform | none |

Boundaries:

- **Gateway** (YARP, BFF) is the only public entry point. It owns the browser session, resolves the tenant and
  enforces module entitlements. It holds no business data.
- **Platform** is the control plane. It owns tenants and billing and orchestrates provisioning of the other modules.
- **Contracts** holds integration event schemas only. Services never share domain types or databases.
- Integration events use the envelope `{ event_id, tenant_id, type, occurred_at, payload }`. Producers write
  through a transactional outbox, consumers are idempotent (inbox keyed by `event_id`). Messaging runs on
  Wolverine over RabbitMQ.
- Third-party apps are extended through their plugin/module systems and adapters, never forked.

## Consequences

- Reports and Customer 360 are eventually consistent (seconds of lag). This is acceptable for analytics,
  and is shown explicitly in the UI where it matters.
- Adding a module means defining which events it publishes and consumes, not adding cross-database joins.
- Replacing the commerce engine is bounded: only the adapter and the event mapping change.
