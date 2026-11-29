import { describe, expect, it } from 'vitest'
import { customerItem, customerList, customerProfile, statement, summary } from '../test-harness.tsx'
import { parseBillingStatement, parseCustomerList, parseCustomerProfile, parseReportSummary } from './parsers.ts'

describe('parseCustomerList', () => {
  it('accepts the server payload', () => {
    const payload = customerList([customerItem(1), customerItem(2, { email: null, lastOrderAt: null, segment: 'vip' })])
    const parsed = parseCustomerList(payload)
    expect(parsed.total).toBe(2)
    expect(parsed.segments).toEqual({ new: 3, repeat: 2, vip: 1 })
    expect(parsed.customers[1]).toMatchObject({ email: null, lastOrderAt: null, segment: 'vip' })
    expect(parsed.customers[0]!.lifetimeValue).toEqual([{ currencyCode: 'usd', amount: 120.5 }])
  })

  it('takes an absent nullable field as null', () => {
    const { email, ...rest } = customerItem(1)
    expect(email).toBeDefined()
    expect(parseCustomerList(customerList([rest])).customers[0]!.email).toBeNull()
  })

  it.each([
    ['not an object', []],
    ['a missing total', { ...customerList([]), total: undefined }],
    ['a string total', customerList([], { total: '1' })],
    ['a fractional total', customerList([], { total: 1.5 })],
    ['missing segment counts', customerList([], { segments: { new: 1, repeat: 2 } })],
    ['customers that is not a list', customerList([], { customers: {} })],
    ['an unknown segment', customerList([customerItem(1, { segment: 'gold' })])],
    ['an upper-case segment', customerList([customerItem(1, { segment: 'VIP' })])],
    ['hasAccount as a string', customerList([customerItem(1, { hasAccount: 'yes' })])],
    ['a missing customerId', customerList([customerItem(1, { customerId: undefined })])],
    ['a numeric email', customerList([customerItem(1, { email: 5 })])],
    ['an amount as a string', customerList([customerItem(1, { lifetimeValue: [{ currencyCode: 'usd', amount: '1' }] })])],
  ])('rejects %s', (_name, payload) => {
    expect(() => parseCustomerList(payload)).toThrow()
  })
})

describe('parseCustomerProfile', () => {
  it('accepts the server payload', () => {
    const parsed = parseCustomerProfile(customerProfile())
    expect(parsed.orders).toHaveLength(2)
    expect(parsed.orders[0]).toMatchObject({ displayId: 1001, paymentStatus: 'captured', capturedAmount: 50 })
    expect(parsed.orders[1]).toMatchObject({ paymentStatus: 'awaiting', capturedAmount: null, capturedAt: null })
  })

  it('accepts a customer without orders and without an email', () => {
    const parsed = parseCustomerProfile(customerProfile({ orders: [], email: null, firstOrderAt: null, lastOrderAt: null }))
    expect(parsed.orders).toEqual([])
    expect(parsed.email).toBeNull()
  })

  it('rejects an unknown payment status', () => {
    const profile = customerProfile()
    const orders = [{ ...(profile.orders[0] as object), paymentStatus: 'refunded' }]
    expect(() => parseCustomerProfile({ ...profile, orders })).toThrow()
  })

  it('rejects a payment status in the wrong case', () => {
    const profile = customerProfile()
    const orders = [{ ...(profile.orders[0] as object), paymentStatus: 'Captured' }]
    expect(() => parseCustomerProfile({ ...profile, orders })).toThrow()
  })

  it.each([
    ['an unknown segment', customerProfile({ segment: 'gold' })],
    ['a missing orders list', customerProfile({ orders: undefined })],
    ['a displayId as a string', customerProfile({ orders: [{ ...(customerProfile().orders[0] as object), displayId: '1001' }] })],
    ['a missing total in an order', customerProfile({ orders: [{ ...(customerProfile().orders[0] as object), total: undefined }] })],
    ['null', null],
  ])('rejects %s', (_name, payload) => {
    expect(() => parseCustomerProfile(payload)).toThrow()
  })
})

describe('parseBillingStatement', () => {
  it('accepts the server payload', () => {
    const parsed = parseBillingStatement(statement())
    expect(parsed.period).toBe('2026-11')
    expect(parsed.subscription).toEqual({ planCode: 'pro', monthlyPrice: 30 })
    expect(parsed.commissions[0]).toEqual({ currencyCode: 'usd', capturedTotal: 200, commissionTotal: 4, entries: 2 })
    expect(parsed.entries).toHaveLength(2)
  })

  it('accepts a statement without a subscription', () => {
    expect(parseBillingStatement(statement({ subscription: null })).subscription).toBeNull()
  })

  it.each([
    ['a missing period', statement({ period: undefined })],
    ['a subscription of the wrong shape', statement({ subscription: { planCode: 'pro' } })],
    ['commissions that is not a list', statement({ commissions: 'none' })],
    ['an entry without a payment id', statement({ entries: [{ orderId: 'o' }] })],
    ['a rate as a string', statement({ entries: [{ ...(statement().entries[0] as object), ratePercent: '2' }] })],
    ['an array', []],
  ])('rejects %s', (_name, payload) => {
    expect(() => parseBillingStatement(payload)).toThrow()
  })
})

describe('parseReportSummary', () => {
  it('accepts the server payload', () => {
    const parsed = parseReportSummary(summary())
    expect(parsed.currencies[0]).toMatchObject({ currency: 'usd', ordersPlaced: 3, netRevenue: 245 })
    expect(parsed.daily[0]).toEqual({ date: '2026-11-03', currency: 'usd', ordersPlaced: 2, revenue: 150 })
    expect(parsed.topCustomers[0]).toMatchObject({ customerId: 'cus_1', orders: 2 })
  })

  it('accepts empty lists and a guest top customer', () => {
    expect(parseReportSummary(summary({ currencies: [], daily: [], topCustomers: [] })).currencies).toEqual([])
    const guest = { customerId: 'cus_2', email: null, currency: 'usd', revenue: 1, orders: 1 }
    expect(parseReportSummary(summary({ topCustomers: [guest] })).topCustomers[0]!.email).toBeNull()
  })

  it.each([
    ['a missing generatedAt', summary({ generatedAt: undefined })],
    ['a missing daily list', summary({ daily: undefined })],
    ['a currency report without revenue', summary({ currencies: [{ currency: 'usd', ordersPlaced: 1 }] })],
    ['ordersPlaced as a string', summary({ currencies: [{ ...(summary().currencies[0] as object), ordersPlaced: '3' }] })],
    ['a daily row without a date', summary({ daily: [{ currency: 'usd', ordersPlaced: 1, revenue: 1 }] })],
    ['a top customer without orders', summary({ topCustomers: [{ customerId: 'c', email: null, currency: 'usd', revenue: 1 }] })],
    ['null', null],
  ])('rejects %s', (_name, payload) => {
    expect(() => parseReportSummary(payload)).toThrow()
  })
})
