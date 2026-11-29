// Payloads of the platform API for the pages (GET /api/platform/{crm,billing,reports}/...), as the server sends them.

export type CustomerSegment = 'new' | 'repeat' | 'vip'
export type PaymentStatus = 'awaiting' | 'captured'

export interface CurrencyAmount {
  readonly currencyCode: string
  readonly amount: number
}

export interface SegmentCounts {
  readonly new: number
  readonly repeat: number
  readonly vip: number
}

export interface CustomerListItem {
  readonly customerId: string
  readonly email: string | null
  readonly hasAccount: boolean
  readonly createdAt: string
  readonly orderCount: number
  readonly lastOrderAt: string | null
  readonly lifetimeValue: readonly CurrencyAmount[]
  readonly segment: CustomerSegment
}

export interface CustomerList {
  readonly segments: SegmentCounts
  readonly total: number
  readonly limit: number
  readonly offset: number
  readonly customers: readonly CustomerListItem[]
}

export interface CustomerOrder {
  readonly orderId: string
  readonly displayId: number
  readonly placedAt: string
  readonly currencyCode: string
  readonly total: number
  readonly paymentStatus: PaymentStatus
  readonly capturedAmount: number | null
  readonly capturedAt: string | null
}

export interface CustomerProfile {
  readonly customerId: string
  readonly email: string | null
  readonly hasAccount: boolean
  readonly createdAt: string
  readonly orderCount: number
  readonly lastOrderAt: string | null
  readonly firstOrderAt: string | null
  readonly lifetimeValue: readonly CurrencyAmount[]
  readonly segment: CustomerSegment
  readonly orders: readonly CustomerOrder[]
}

export interface BillingSubscription {
  readonly planCode: string
  readonly monthlyPrice: number
}

export interface CurrencyCommission {
  readonly currencyCode: string
  readonly capturedTotal: number
  readonly commissionTotal: number
  readonly entries: number
}

export interface CommissionEntry {
  readonly paymentId: string
  readonly orderId: string
  readonly currencyCode: string
  readonly capturedAmount: number
  readonly planCode: string
  readonly ratePercent: number
  readonly commissionAmount: number
  readonly capturedAt: string
}

export interface BillingStatement {
  readonly period: string
  readonly subscription: BillingSubscription | null
  readonly commissions: readonly CurrencyCommission[]
  readonly entries: readonly CommissionEntry[]
}

export interface CurrencyReport {
  readonly currency: string
  readonly ordersPlaced: number
  readonly orderValue: number
  readonly revenue: number
  readonly commission: number
  readonly netRevenue: number
}

export interface DailyReport {
  readonly date: string
  readonly currency: string
  readonly ordersPlaced: number
  readonly revenue: number
}

export interface TopCustomer {
  readonly customerId: string
  readonly email: string | null
  readonly currency: string
  readonly revenue: number
  readonly orders: number
}

export interface ReportSummary {
  readonly period: string
  readonly generatedAt: string
  readonly currencies: readonly CurrencyReport[]
  readonly daily: readonly DailyReport[]
  readonly topCustomers: readonly TopCustomer[]
}
