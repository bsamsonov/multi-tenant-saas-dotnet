import { connect, type Options } from "amqplib"
import { createHash, randomUUID } from "node:crypto"
import { context, propagation, SpanKind, SpanStatusCode, trace } from "@medusajs/framework/opentelemetry/api"

export const ONEBIZ_EVENTS_EXCHANGE = "onebiz.events"

/**
 * Fixed UUID v5 namespace shared with OneBiz.Contracts (`EventTypes.CommerceEventIdNamespace`).
 * End-to-end tests rely on this value to predict event IDs.
 */
export const EVENT_ID_NAMESPACE = "5b0e7a3c-2f4d-4c1e-9a6b-8d3f1e2c4b70"

// Without an SDK registered (telemetry off) this is a no-op tracer: spans are not recorded and inject writes nothing.
const tracer = trace.getTracer("onebiz.commerce-events")

const CONFIRM_TIMEOUT_MS = 5_000
const CLOSE_TIMEOUT_MS = 2_000
const NAMESPACE_BYTES = Buffer.from(EVENT_ID_NAMESPACE.replace(/-/g, ""), "hex")
const DECIMAL_PATTERN = /^-?\d+(?:\.\d+)?$/

type ConfirmChannel = Awaited<ReturnType<Awaited<ReturnType<typeof connect>>["createConfirmChannel"]>>

interface PublisherChannel {
  channel: ConfirmChannel
  pending: Map<string, { messageId: string; returned: boolean }>
  recycle(): void
}

export interface EventLogger {
  error(message: string): void
  warn(message: string): void
}

let channelPromise: Promise<PublisherChannel> | null = null

/**
 * Computes an RFC 9562 UUID v5 (SHA-1) from `${tenantSlug}:${medusaEventName}:${entityId}`
 * so a re-emitted Medusa event for the same entity yields the same `event_id` and the Platform inbox drops it.
 */
export function deterministicEventId(tenantSlug: string, medusaEventName: string, entityId: string): string {
  const name = `${tenantSlug}:${medusaEventName}:${entityId}`
  const digest = createHash("sha1").update(NAMESPACE_BYTES).update(name, "utf8").digest()
  const bytes = Buffer.from(digest.subarray(0, 16))
  // Version 5 (SHA-1) and RFC 9562 variant bits.
  bytes[6] = (bytes[6] & 0x0f) | 0x50
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = bytes.toString("hex")
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`
}

/** Normalizes Medusa numeric / BigNumber-like values into a decimal string so JSON never loses precision via floats. */
export function toDecimalString(value: unknown, fieldName: string): string {
  if (typeof value === "number") {
    if (!Number.isFinite(value)) {
      throw new Error(`Invalid decimal value for ${fieldName}: ${String(value)}`)
    }
    return value.toString()
  }

  if (typeof value === "bigint") {
    return value.toString()
  }

  if (typeof value === "string") {
    const trimmed = value.trim()
    if (DECIMAL_PATTERN.test(trimmed)) {
      return trimmed
    }
    throw new Error(`Invalid decimal string for ${fieldName}: "${value}"`)
  }

  if (typeof value === "object" && value !== null) {
    const record = value as Record<string, unknown>
    if ("value" in record && record.value !== undefined && record.value !== null) {
      return toDecimalString(record.value, fieldName)
    }
    if ("numeric" in record && typeof record.numeric === "number" && Number.isFinite(record.numeric)) {
      return record.numeric.toString()
    }
    if (typeof record.toString === "function") {
      const text = String(value).trim()
      if (DECIMAL_PATTERN.test(text)) {
        return text
      }
    }
  }

  throw new Error(`Unsupported decimal value for ${fieldName}: ${String(value)}`)
}

/** Converts a Medusa Date or ISO string to an ISO-8601 UTC timestamp, or null when absent/invalid. */
export function toIsoTimestamp(value: unknown): string | null {
  if (value instanceof Date) {
    return Number.isNaN(value.getTime()) ? null : value.toISOString()
  }
  if (typeof value === "string" && value.trim().length > 0) {
    const parsed = new Date(value)
    return Number.isNaN(parsed.getTime()) ? null : parsed.toISOString()
  }
  return null
}

/**
 * Publishes a commerce domain event to RabbitMQ (`onebiz.events`, topic, durable) with publisher confirms.
 * There is no transactional outbox on the Medusa side: a broker outage loses the event. Accepted for this POC;
 * production should switch to the Redis event bus with retries or run a reconciliation job against the Admin API.
 */
export async function publishCommerceEvent(
  type: string,
  medusaEventName: string,
  entityId: string,
  occurredAt: string | Date | null | undefined,
  payload: Record<string, unknown>,
  logger: EventLogger,
): Promise<void> {
  let eventId = "unassigned"
  try {
    const tenantSlug = requiredEnv("ONEBIZ_TENANT_SLUG")
    eventId = deterministicEventId(tenantSlug, medusaEventName, entityId)
    const occurredAtIso = toIsoTimestamp(occurredAt) ?? new Date().toISOString()
    const envelope = {
      event_id: eventId,
      tenant_slug: tenantSlug,
      type,
      occurred_at: occurredAtIso,
      payload,
    }

    const publisher = await getChannel()
    const body = Buffer.from(JSON.stringify(envelope), "utf8")
    const span = tracer.startSpan(`${type} publish`, {
      kind: SpanKind.PRODUCER,
      attributes: {
        "messaging.system": "rabbitmq",
        "messaging.operation.type": "publish",
        "messaging.destination.name": ONEBIZ_EVENTS_EXCHANGE,
        "messaging.rabbitmq.destination.routing_key": type,
        "messaging.message.id": eventId,
        "onebiz.tenant_slug": tenantSlug,
        "onebiz.entity_id": entityId,
        // Lets `aspire otel traces --search <order id>` find the trace of an order event.
        ...(typeof payload.order_id === "string" ? { "onebiz.order_id": payload.order_id } : {}),
      },
    })
    try {
      // The W3C trace context travels in the AMQP headers so the platform's consumer span joins this trace.
      const headers: Record<string, string> = {}
      propagation.inject(trace.setSpan(context.active(), span), headers)
      await publishWithConfirm(publisher, type, body, {
        type,
        messageId: eventId,
        contentType: "application/json",
        mandatory: true,
        persistent: true,
        timestamp: Math.floor(Date.parse(occurredAtIso) / 1000),
        headers: withParentId(headers),
      })
    } catch (error) {
      span.setStatus({ code: SpanStatusCode.ERROR, message: error instanceof Error ? error.message : String(error) })
      throw error
    } finally {
      span.end()
    }
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    logger.error(
      `Failed to publish commerce event ${type} (event_id=${eventId}, entity_id=${entityId}): ${message}`,
    )
    throw error
  }
}

/**
 * Wolverine links a consumed message to its trace only through the `parent-id` header (the whole `traceparent` value);
 * it ignores `traceparent` itself. Send both: `traceparent` is the standard, `parent-id` is what the platform reads.
 */
function withParentId(headers: Record<string, string>): Record<string, string> {
  const traceparent = headers.traceparent
  return traceparent ? { ...headers, "parent-id": traceparent } : headers
}

async function getChannel(): Promise<PublisherChannel> {
  if (channelPromise) {
    return channelPromise
  }

  const url = requiredEnv("RABBITMQ_URL")
  const pending = (async () => {
    const connection = await connect(url)
    const reset = () => {
      if (channelPromise === pending) {
        channelPromise = null
      }
    }
    connection.on("error", reset)
    connection.on("close", reset)

    try {
      const channel = await connection.createConfirmChannel()
      channel.on("error", reset)
      channel.on("close", reset)
      const inFlight: PublisherChannel["pending"] = new Map()
      channel.on("return", ({ properties: { messageId, correlationId } }) => {
        const publish = correlationId === undefined ? undefined : inFlight.get(correlationId)
        if (publish && publish.messageId === messageId) {
          publish.returned = true
        }
      })
      // Match Wolverine's exact exchange declaration (durable topic, no extra arguments).
      await channel.assertExchange(ONEBIZ_EVENTS_EXCHANGE, "topic", { durable: true })
      let recycled = false
      const recycle = () => {
        if (recycled) {
          return
        }
        recycled = true
        reset()
        // amqplib waits for ConnectionCloseOk indefinitely, so destroy the socket if a stalled broker never answers.
        const closing = Promise.allSettled([channel.close(), connection.close()])
        const forceClose = setTimeout(() => {
          const transport = (connection as unknown as { connection?: { stream?: { destroy?: () => void } } })
            .connection?.stream
          transport?.destroy?.()
        }, CLOSE_TIMEOUT_MS)
        forceClose.unref()
        void closing.finally(() => clearTimeout(forceClose))
      }
      return { channel, pending: inFlight, recycle }
    } catch (error) {
      reset()
      await connection.close().catch(() => undefined)
      throw error
    }
  })()

  channelPromise = pending
  pending.catch(() => {
    if (channelPromise === pending) {
      channelPromise = null
    }
  })
  return pending
}

async function publishWithConfirm(
  { channel, pending, recycle }: PublisherChannel,
  routingKey: string,
  body: Buffer,
  options: Options.Publish & { messageId: string },
): Promise<void> {
  // Concurrent deliveries of the same event keep their message ID and have distinct publish confirmations.
  const correlationId = randomUUID()
  const publish = { messageId: options.messageId, returned: false }
  pending.set(correlationId, publish)
  let timer: ReturnType<typeof setTimeout> | undefined
  try {
    await new Promise<void>((resolve, reject) => {
      timer = setTimeout(() => {
        reject(new Error(`RabbitMQ publish confirmation timed out after ${CONFIRM_TIMEOUT_MS}ms`))
        recycle()
      }, CONFIRM_TIMEOUT_MS)
      timer.unref?.()
      channel.publish(ONEBIZ_EVENTS_EXCHANGE, routingKey, body, { ...options, correlationId }, (error: unknown) => {
        // RabbitMQ sends basic.return before basic.ack for mandatory unroutable publishes.
        if (publish.returned) {
          reject(new Error("no queue bound, is the platform running?"))
        } else if (error) {
          reject(error)
        } else {
          resolve()
        }
      })
    })
  } finally {
    pending.delete(correlationId)
    if (timer !== undefined) {
      clearTimeout(timer)
    }
  }
}

function requiredEnv(name: string): string {
  const value = process.env[name]?.trim()
  if (!value) {
    throw new Error(`Environment variable ${name} is required to publish OneBiz commerce events`)
  }
  return value
}
