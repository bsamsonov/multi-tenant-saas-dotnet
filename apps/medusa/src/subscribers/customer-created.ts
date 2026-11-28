import type { SubscriberArgs, SubscriberConfig } from "@medusajs/framework"
import { ContainerRegistrationKeys } from "@medusajs/framework/utils"
import { publishCommerceEvent, toIsoTimestamp } from "../lib/onebiz-events"

export default async function customerCreatedHandler({
  event: { data },
  container,
}: SubscriberArgs<{ id: string }>) {
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const query = container.resolve(ContainerRegistrationKeys.QUERY)

  const { data: customers } = await query.graph({
    entity: "customer",
    fields: ["id", "email", "has_account", "created_at"],
    filters: { id: data.id },
  })

  const customer = customers[0]
  if (!customer) {
    logger.warn(`Skipping commerce.customer.created: customer ${data.id} was not found`)
    return
  }

  const occurredAt = toIsoTimestamp(customer.created_at) ?? new Date().toISOString()
  await publishCommerceEvent(
    "commerce.customer.created",
    "customer.created",
    customer.id,
    occurredAt,
    {
      customer_id: customer.id,
      email: customer.email ?? null,
      has_account: Boolean(customer.has_account),
    },
    logger,
  )
}

export const config: SubscriberConfig = {
  event: ["customer.created", "customer.customer.created"],
}
