# ADR-005: Integration events with a transactional outbox

- **Status:** accepted
- **Date:** 2026-11-28

## Context

Services must learn about changes that happen elsewhere. The first case is a plan change: the Platform ends one
subscription and starts another, and every gateway instance must drop its cached entitlements
([ADR-004](0004-entitlements-and-rate-limits-at-the-gateway.md)). Invalidation from the gateway that proxied the
request is not enough, because it misses changes made by anything else and leaves other instances to wait for cache
expiry. Later the commerce engine (Medusa, a Node application) will publish order and customer events, so the wire
format cannot depend on .NET types.

The obvious implementation has the dual-write problem. A service commits to the database and then publishes to the
broker. A crash between the two loses the event for good. Publishing first and committing after sends events for
changes that never happened. A database and a broker cannot share one transaction.

## Decision

Integration events go through RabbitMQ, sent with Wolverine (MIT, 6.66.0) and a transactional outbox in
PostgreSQL. The event is written in the same database transaction as the change that causes it.

**Contract**

- One JSON envelope for every event: `event_id` (UUID v7), `tenant_id`, `type`, `occurred_at` and `payload`, in
  snake_case. The types live in `OneBiz.Contracts`, which has no dependencies, so any service can reference it.
  A publisher in another language needs only the JSON shape.
- Topic exchange `onebiz.events`. The routing key is the event type (`subscription.changed`), and the AMQP `type`
  property carries the same value, so a consumer finds the message type without any Wolverine-specific header.
- One durable queue per consuming service (`gateway.entitlements`), bound by pattern (`subscription.*`). Instances
  of one service are competing consumers on that queue, so each event is handled by one instance. A new consuming
  service gets its own queue and its own copy of every event.

**Producer**

- Wolverine envelope tables are mapped into `PlatformDbContext` (`MapWolverineEnvelopeStorage`) and excluded from
  EF Core migrations. The plan change inserts the new subscription and the outgoing envelope in one
  `SaveChangesAsync`, so both commit or neither does.
- Every attempt of the execution strategy creates a fresh outbox. A retry after a transient failure does not reuse
  messages from a rolled-back attempt. The flush runs after the commit and outside the strategy: it only hands the
  stored envelope to the background sender, and a flush failure must not replay a committed change. If the flush
  never happens (a crash), Wolverine's durability agent finds the stored envelope and sends it.
- Publisher confirmations are on, so the envelope is removed from the outbox only after the broker accepted it.
- The `wolverine` schema is created by the migration service with owner rights (`WolverineStorage.ProvisionAsync`),
  and `onebiz_app` gets DML only ([ADR-003](0003-row-level-security-and-app-role.md)). The API uses
  `AutoCreate.None` and never runs DDL.

**Consumers**

- Delivery is at-least-once: a redelivery after a lost acknowledgment, or a send after a crash, produces
  duplicates. Every consumer must be idempotent, keyed by `event_id`.
- The gateway handles the event inline, so the message is acknowledged after the handler finishes. It advances the
  tenant's cache generation in Redis and records the applied `event_id` in the same atomic script. A duplicate, even
  an out-of-order one, cannot bring back an evicted cache key. Failures retry three times with a short cooldown and
  then go to the error queue.
- A consumer that writes to a database will use a durable inbox or a dedup table in the same transaction as its
  writes. This comes with the commerce events.

## Consequences

- An event exists if and only if the change was committed, and a broker outage delays events instead of losing
  them. Tests can use Wolverine message tracking and check the stored envelopes without a running broker.
- Wolverine generates handler code at startup. The gateway uses runtime compilation, which costs startup time and
  needs the compiler at runtime. A production build should use pre-generated static code.
- The `wolverine` schema is one more thing to provision and grant. A new environment without the migration service
  run first has no outbox tables, so the API cannot store outgoing envelopes and plan changes fail.
- The outbox tables are outside RLS so the relay can process events for all tenants. Envelope payloads must limit
  tenant-sensitive data to identifiers and plan codes. For production, evaluate a separate relay role and
  INSERT-only access to the outgoing table for the API role, including the API's post-commit send and cleanup path.
- Consumers see changes after a delay, so the system is eventually consistent. The gateway still invalidates
  synchronously after a proxied plan change, to keep read-your-writes for the user who made it. The event covers
  every other instance and every other source of change.
- Ordering is not guaranteed across retries, competing consumers and redelivery. Consumers must not rely on it:
  the generation script is safe in any order, and events carry `occurred_at` for consumers that need to compare.
- Both services declare the durable exchange, queue and binding in every environment. Declarations are idempotent,
  and events can queue before the gateway starts. With least-privilege broker users, provision the same topology
  through broker definitions or infrastructure as code and remove `AutoProvision()`.
- The envelope contract is public. Renaming a field or a type is a breaking change for every consumer and needs
  versioning (a new event type), not an edit.

## Alternatives considered

- **Publish after the commit.** The simplest code, and it loses the event when the process dies between the commit
  and the publish. For plan changes that means a stale cache on every gateway until expiry. Rejected.
- **MassTransit.** A mature bus with an outbox, but it moved to a commercial license for new major versions. We
  want a free dependency we can upgrade. Rejected.
- **Raw `RabbitMQ.Client`.** No dependency beyond the driver, and everything else by hand: the outbox table and its
  relay, retries, dead-letter handling, topology and confirmations. Wolverine already provides these. Rejected.
- **CAP.** Provides an outbox for .NET, but with its own message model and tables, and less support for the
  handler and testing style used here. Rejected.
- **Change data capture (Debezium) on the outbox table.** Gives the strongest delivery guarantees without a polling
  relay, but adds Kafka Connect or a similar runtime, connector operations and replication slots to manage. Too
  much infrastructure for a POC. It stays a production option, and the outbox table design does not prevent it.
- **Wolverine 7.0 release candidate.** Not stable yet. We stay on 6.66.0 and upgrade after the release.
