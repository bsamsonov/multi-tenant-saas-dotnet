import type { SubscriberArgs, SubscriberConfig } from "@medusajs/framework"
import { ContainerRegistrationKeys } from "@medusajs/framework/utils"
import { publishCommerceEvent, toDecimalString, toIsoTimestamp } from "../lib/onebiz-events"

export default async function orderPlacedHandler({
  event: { data },
  container,
}: SubscriberArgs<{ id: string }>) {
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const query = container.resolve(ContainerRegistrationKeys.QUERY)

  const { data: orders } = await query.graph({
    entity: "order",
    fields: ["id", "display_id", "email", "currency_code", "total", "customer_id", "created_at"],
    filters: { id: data.id },
  })

  const order = orders[0]
  if (!order) {
    logger.warn(`Skipping commerce.order.placed: order ${data.id} was not found`)
    return
  }

  const occurredAt = toIsoTimestamp(order.created_at) ?? new Date().toISOString()
  await publishCommerceEvent(
    "commerce.order.placed",
    "order.placed",
    order.id,
    occurredAt,
    {
      order_id: order.id,
      display_id: Number(order.display_id),
      email: order.email ?? null,
      currency_code: order.currency_code,
      total: toDecimalString(order.total, "order.total"),
      customer_id: order.customer_id ?? null,
    },
    logger,
  )
}

export const config: SubscriberConfig = {
  event: "order.placed",
}
