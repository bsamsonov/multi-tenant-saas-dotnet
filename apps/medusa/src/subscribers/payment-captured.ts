import type { SubscriberArgs, SubscriberConfig } from "@medusajs/framework"
import { ContainerRegistrationKeys } from "@medusajs/framework/utils"
import { publishCommerceEvent, toDecimalString, toIsoTimestamp } from "../lib/onebiz-events"

interface LinkedPaymentCollection {
  order?: { id?: string | null } | Array<{ id?: string | null }> | null
}

export default async function paymentCapturedHandler({
  event: { data },
  container,
}: SubscriberArgs<{ id: string }>) {
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const query = container.resolve(ContainerRegistrationKeys.QUERY)

  const { data: payments } = await query.graph({
    entity: "payment",
    fields: ["id", "amount", "currency_code", "captured_at", "payment_collection.order.id"],
    filters: { id: data.id },
  })

  const payment = payments[0] as
    | {
        id: string
        amount: unknown
        currency_code: string
        captured_at?: string | Date | null
        payment_collection?: LinkedPaymentCollection | null
      }
    | undefined
  if (!payment) {
    logger.warn(`Skipping commerce.payment.captured: payment ${data.id} was not found`)
    return
  }

  const linkedOrder = payment.payment_collection?.order
  const orderId = Array.isArray(linkedOrder) ? linkedOrder[0]?.id : linkedOrder?.id
  if (!orderId) {
    logger.warn(`Skipping commerce.payment.captured: payment ${payment.id} has no linked order`)
    return
  }

  const capturedAt = toIsoTimestamp(payment.captured_at) ?? new Date().toISOString()
  await publishCommerceEvent(
    "commerce.payment.captured",
    "payment.captured",
    payment.id,
    capturedAt,
    {
      payment_id: payment.id,
      order_id: orderId,
      amount: toDecimalString(payment.amount, "payment.amount"),
      currency_code: payment.currency_code,
      captured_at: capturedAt,
    },
    logger,
  )
}

export const config: SubscriberConfig = {
  event: "payment.captured",
}
