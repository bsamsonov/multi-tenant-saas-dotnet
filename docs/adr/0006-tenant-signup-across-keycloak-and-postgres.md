# ADR-006: Tenant signup across Keycloak and PostgreSQL

- **Status:** accepted
- **Date:** 2026-11-28

## Context

A logged-in user can create a business. The result lives in two systems that cannot share a transaction: a Keycloak
organization (the identity side, which puts the `organization` claim into tokens) and a tenant row with its first
subscription in PostgreSQL (the control plane). A failure between the two steps leaves one without the other.

Two constraints from earlier decisions shape the database step. The application role has no INSERT on `tenants`,
because the catalog has no RLS and a cascade would bypass the subscription policy
([ADR-003](0003-row-level-security-and-app-role.md)), and `subscriptions` has FORCED row-level security, so even a
privileged insert must name a tenant. The new tenant must also be announced to the provisioning worker without the
dual-write problem ([ADR-005](0005-integration-events-with-a-transactional-outbox.md)).

## Decision

**Order and compensation**

- Signup runs in a fixed order: create the Keycloak organization, add the caller as a member, then one PostgreSQL
  transaction that stores the tenant, the `free` subscription and `tenant.created` in the Wolverine outbox.
- If a step fails, the platform deletes the organization, but only when the tenant row is certainly absent. A
  failure can also come after the commit (a lost acknowledgment, an error after the transaction), and a tenant
  without its organization is worse than an orphaned organization. When the state cannot be read, the organization
  is kept and the case is logged. A lost commit acknowledgment is resolved by checking for the tenant row, which
  commits together with the outbox envelope.
- The reasoning for the order: an organization without a tenant row is harmless (requests for it get "Tenant is not
  provisioned") and can be deleted. A tenant row without an organization is a tenant nobody can log in to.
- Compensation is best effort and not cancellable: the caller may be gone, the orphan should still go.
- After the commit, the post-commit flush failure is logged and ignored. The envelope is stored, and the durability
  agent sends it.

**Privileged database path**

- `provision_tenant(id, slug, name, plan_code, created_at)` is a `SECURITY DEFINER` function owned by the migration
  role. It inserts the tenant and its first active subscription and does nothing else. `onebiz_app` gets
  `EXECUTE`, and `REVOKE ALL ... FROM PUBLIC` removes the default grant.
- The function has a fixed `search_path = pg_catalog, public`, so a caller cannot shadow `tenants`, `plans` or
  built-in functions.
- It validates its arguments again (slug pattern, trimmed name of 1 to 100 characters, known plan, required id and
  timestamp), as defence in depth next to the API validation.
- FORCED RLS on `subscriptions` is satisfied with the regular policy: the function calls
  `set_config('app.tenant_id', id, true)` before the insert. The function-level clause `SET app.tenant_id = ''`
  makes PostgreSQL save the caller's value on entry and restore it on exit, so the new tenant does not leak into the
  rest of the transaction or the pooled session.

**Keycloak access**

- The Platform calls the Admin REST API as the service account of the confidential client `onebiz-provisioner`
  (client credentials, no browser flows). Its secret is a generated Aspire parameter, persisted in the AppHost user
  secrets and shared with the realm import. It is not in the repository.
- The service account has two roles of `realm-management`: `manage-realm` (create and delete organizations, 403
  without it) and `manage-users` (add members, 403 without it). This was verified on Keycloak 26.8.2.
- Since Keycloak 26.8.2 the Admin REST API rejects tokens without the `kc-admin-api` client scope with 401, so the
  default scopes of the client are `basic`, `roles` and `kc-admin-api`.
- The token is cached in a singleton until 30 seconds before expiry, with one token request at a time.

**Retries**

- Creating an organization (POST) is never retried by the HTTP resilience pipeline
  (`Retry.DisableFor(HttpMethod.Post)`). After a lost response, a retry would get 409 and report the caller's own
  new slug as taken. A failed POST becomes 502 and the user tries again. GET and DELETE keep the standard retries.
- A 401 is retried once with a fresh token: the request was not processed, so a repeat is safe.

**Naming**

- The organization name and alias are both the slug. Keycloak enforces unique names, and the alias is the value in
  the `organization` claim. The display name goes to the organization description.
- The caller's current token does not contain the new organization. After signup the shell makes a silent
  `GET /bff/login`, which needs no prompt while the Keycloak session lives.

**Event**

- `tenant.created` goes to the topic exchange `onebiz.events` with the routing key `tenant.created`. The durable
  queue `provisioning.tenants` (pattern `tenant.*`) is declared on the publisher, so the event waits there for the
  provisioning worker of step 3.3 instead of being dropped by an exchange with no bound queue.

## Consequences

- No state is lost silently in the common failures: a failure before the commit leaves nothing, or an organization
  that is deleted, and a failure after the commit keeps the tenant and its event.
- Compensation can fail too. The organization is then orphaned: it is logged as an error and needs manual cleanup.
  It costs a slug in Keycloak and gives access to nothing. A reconciliation job that compares organizations with
  tenant rows is a follow-up.
- Slug uniqueness is enforced twice, by Keycloak (409) and by the unique index on `tenants`, with a cheap pre-check
  before both. A race ends in 409 for the loser, and its organization is deleted.
- Signup is not idempotent across client retries. A second request with the same slug after a success gets 409.
- The service account is broader than needed: `manage-realm` and `manage-users` act on the whole realm. Narrowing
  it to organization-scoped permissions needs fine-grained admin permissions (FGAP v2) and is a production follow-up.
- The new function is the only way for the application role to create a tenant, and it is a place where a mistake
  bypasses ADR-003. It does one insert pair, validates its input, and has its own tests; extending it needs the
  same care as a new grant.
- Signup depends on Keycloak being up. When it is not, users get 502 and no data is created.

## Alternatives considered

- **Database first, then Keycloak.** A failure in Keycloak leaves a tenant row nobody can use, and cleaning it up
  needs a delete the application role must not have. Rejected.
- **A saga or process manager.** Persisted steps and retries give a full recovery story, but the flow has two
  steps and one compensation. The infrastructure and states cost more than they save at this size. Rejected.
- **Keycloak as the only source of tenants.** No second system, but plans, subscriptions, RLS and the foreign keys
  all need a tenant row, and every query would go through the Admin API. Rejected.
- **An INSERT grant on `tenants` for the application role.** The simplest change, and it breaks ADR-003: a request
  scoped to one tenant could then also create tenants and, through the catalog, reach other tenants' rows. Rejected.
- **A BYPASSRLS role or a separate connection string for signup.** A second credential in the API with the power to
  read every tenant's rows, and a connection that skips the interceptor. Rejected.
- **An RLS policy exception for `subscriptions`.** Weakens the policy that every table is tested for, to serve one
  code path. The function sets the tenant instead, and the policy stays the same. Rejected.
