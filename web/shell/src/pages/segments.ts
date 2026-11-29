import type { CustomerSegment } from './types.ts'

export const SEGMENT_LABELS: Readonly<Record<CustomerSegment, string>> = {
  new: 'New',
  repeat: 'Repeat',
  vip: 'VIP',
}

export const PAYMENT_LABELS = { awaiting: 'Awaiting payment', captured: 'Captured' } as const
