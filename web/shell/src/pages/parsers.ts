// Strict parsers for the page payloads: a value of the wrong shape (a missing field, a wrong type, an unknown
// enum string) throws, the same way parseTenant does. Extra fields are ignored.
import { isInteger, isNumber, isRecord } from '../api/guards.ts'
import type {
  BillingStatement,
  BillingSubscription,
  CommissionEntry,
  CurrencyAmount,
  CurrencyCommission,
  CurrencyReport,
  CustomerList,
  CustomerListItem,
  CustomerOrder,
  CustomerProfile,
  CustomerSegment,
  DailyReport,
  PaymentStatus,
  ReportSummary,
  SegmentCounts,
  TopCustomer,
} from './types.ts'

function fail(what: string): never {
  throw new Error(`Unexpected ${what} payload.`)
}

function record(value: unknown, what: string): Record<string, unknown> {
  return isRecord(value) ? value : fail(what)
}

function list<T>(value: unknown, what: string, parseItem: (item: unknown) => T): T[] {
  return Array.isArray(value) ? value.map(parseItem) : fail(what)
}

function str(value: unknown, what: string): string {
  return typeof value === 'string' ? value : fail(what)
}

function num(value: unknown, what: string): number {
  return isNumber(value) ? value : fail(what)
}

function int(value: unknown, what: string): number {
  return isInteger(value) ? value : fail(what)
}

function bool(value: unknown, what: string): boolean {
  return typeof value === 'boolean' ? value : fail(what)
}

/** A string or null; an absent field counts as null. */
function strOrNull(value: unknown, what: string): string | null {
  return value === null || value === undefined ? null : str(value, what)
}

function numOrNull(value: unknown, what: string): number | null {
  return value === null || value === undefined ? null : num(value, what)
}

const SEGMENTS: readonly string[] = ['new', 'repeat', 'vip']
const PAYMENT_STATUSES: readonly string[] = ['awaiting', 'captured']

function segment(value: unknown, what: string): CustomerSegment {
  return typeof value === 'string' && SEGMENTS.includes(value) ? (value as CustomerSegment) : fail(what)
}

function paymentStatus(value: unknown, what: string): PaymentStatus {
  return typeof value === 'string' && PAYMENT_STATUSES.includes(value) ? (value as PaymentStatus) : fail(what)
}

function parseCurrencyAmount(value: unknown): CurrencyAmount {
  const v = record(value, 'currency amount')
  return { currencyCode: str(v.currencyCode, 'currency amount'), amount: num(v.amount, 'currency amount') }
}

function parseSegmentCounts(value: unknown): SegmentCounts {
  const v = record(value, 'segment counts')
  return {
    new: int(v.new, 'segment counts'),
    repeat: int(v.repeat, 'segment counts'),
    vip: int(v.vip, 'segment counts'),
  }
}

function parseCustomerListItem(value: unknown): CustomerListItem {
  const what = 'customer'
  const v = record(value, what)
  return {
    customerId: str(v.customerId, what),
    email: strOrNull(v.email, what),
    hasAccount: bool(v.hasAccount, what),
    createdAt: str(v.createdAt, what),
    orderCount: int(v.orderCount, what),
    lastOrderAt: strOrNull(v.lastOrderAt, what),
    lifetimeValue: list(v.lifetimeValue, what, parseCurrencyAmount),
    segment: segment(v.segment, what),
  }
}

/** GET /api/platform/crm/customers */
export function parseCustomerList(value: unknown): CustomerList {
  const what = 'customer list'
  const v = record(value, what)
  return {
    segments: parseSegmentCounts(v.segments),
    total: int(v.total, what),
    limit: int(v.limit, what),
    offset: int(v.offset, what),
    customers: list(v.customers, what, parseCustomerListItem),
  }
}

function parseCustomerOrder(value: unknown): CustomerOrder {
  const what = 'customer order'
  const v = record(value, what)
  return {
    orderId: str(v.orderId, what),
    displayId: int(v.displayId, what),
    placedAt: str(v.placedAt, what),
    currencyCode: str(v.currencyCode, what),
    total: num(v.total, what),
    paymentStatus: paymentStatus(v.paymentStatus, what),
    capturedAmount: numOrNull(v.capturedAmount, what),
    capturedAt: strOrNull(v.capturedAt, what),
  }
}

/** GET /api/platform/crm/customers/{customerId} */
export function parseCustomerProfile(value: unknown): CustomerProfile {
  const what = 'customer profile'
  const v = record(value, what)
  return {
    customerId: str(v.customerId, what),
    email: strOrNull(v.email, what),
    hasAccount: bool(v.hasAccount, what),
    createdAt: str(v.createdAt, what),
    orderCount: int(v.orderCount, what),
    lastOrderAt: strOrNull(v.lastOrderAt, what),
    firstOrderAt: strOrNull(v.firstOrderAt, what),
    lifetimeValue: list(v.lifetimeValue, what, parseCurrencyAmount),
    segment: segment(v.segment, what),
    orders: list(v.orders, what, parseCustomerOrder),
  }
}

function parseSubscription(value: unknown): BillingSubscription | null {
  if (value === null || value === undefined) {
    return null
  }

  const v = record(value, 'subscription')
  return { planCode: str(v.planCode, 'subscription'), monthlyPrice: num(v.monthlyPrice, 'subscription') }
}

function parseCurrencyCommission(value: unknown): CurrencyCommission {
  const what = 'commission total'
  const v = record(value, what)
  return {
    currencyCode: str(v.currencyCode, what),
    capturedTotal: num(v.capturedTotal, what),
    commissionTotal: num(v.commissionTotal, what),
    entries: int(v.entries, what),
  }
}

function parseCommissionEntry(value: unknown): CommissionEntry {
  const what = 'commission entry'
  const v = record(value, what)
  return {
    paymentId: str(v.paymentId, what),
    orderId: str(v.orderId, what),
    currencyCode: str(v.currencyCode, what),
    capturedAmount: num(v.capturedAmount, what),
    planCode: str(v.planCode, what),
    ratePercent: num(v.ratePercent, what),
    commissionAmount: num(v.commissionAmount, what),
    capturedAt: str(v.capturedAt, what),
  }
}

/** GET /api/platform/billing/statement */
export function parseBillingStatement(value: unknown): BillingStatement {
  const what = 'billing statement'
  const v = record(value, what)
  return {
    period: str(v.period, what),
    subscription: parseSubscription(v.subscription),
    commissions: list(v.commissions, what, parseCurrencyCommission),
    entries: list(v.entries, what, parseCommissionEntry),
  }
}

function parseCurrencyReport(value: unknown): CurrencyReport {
  const what = 'currency report'
  const v = record(value, what)
  return {
    currency: str(v.currency, what),
    ordersPlaced: int(v.ordersPlaced, what),
    orderValue: num(v.orderValue, what),
    revenue: num(v.revenue, what),
    commission: num(v.commission, what),
    netRevenue: num(v.netRevenue, what),
  }
}

function parseDailyReport(value: unknown): DailyReport {
  const what = 'daily report'
  const v = record(value, what)
  return {
    date: str(v.date, what),
    currency: str(v.currency, what),
    ordersPlaced: int(v.ordersPlaced, what),
    revenue: num(v.revenue, what),
  }
}

function parseTopCustomer(value: unknown): TopCustomer {
  const what = 'top customer'
  const v = record(value, what)
  return {
    customerId: str(v.customerId, what),
    email: strOrNull(v.email, what),
    currency: str(v.currency, what),
    revenue: num(v.revenue, what),
    orders: int(v.orders, what),
  }
}

/** GET /api/platform/reports/summary */
export function parseReportSummary(value: unknown): ReportSummary {
  const what = 'report summary'
  const v = record(value, what)
  return {
    period: str(v.period, what),
    generatedAt: str(v.generatedAt, what),
    currencies: list(v.currencies, what, parseCurrencyReport),
    daily: list(v.daily, what, parseDailyReport),
    topCustomers: list(v.topCustomers, what, parseTopCustomer),
  }
}
