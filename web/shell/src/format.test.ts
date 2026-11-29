import { describe, expect, it } from 'vitest'
import { customerName, formatDate, formatMoney, formatMoneyList, formatPlanPrice, NO_DATA } from './format.ts'

describe('formatMoney', () => {
  it('formats a currency amount', () => {
    expect(formatMoney(12.5, 'USD')).toBe('$12.50')
  })

  it('upper-cases the lower-case codes Medusa sends', () => {
    expect(formatMoney(12.5, 'eur')).toBe('€12.50')
    expect(formatMoney(1234.5, 'usd')).toBe('$1,234.50')
  })

  it('keeps two decimals for a zero-decimal currency, so a small commission is not rounded away', () => {
    expect(formatMoney(0.49, 'jpy')).toContain('0.49')
    expect(formatMoney(1500, 'jpy')).toContain('1,500.00')
  })

  it('keeps the precision of a three-decimal currency', () => {
    expect(formatMoney(0.004, 'kwd')).toContain('0.004')
    expect(formatMoney(0.0045, 'kwd')).toContain('0.005')
  })

  it('falls back to "12.50 CODE" when Intl rejects the code', () => {
    expect(formatMoney(12.5, 'x')).toBe('12.50 X')
    expect(formatMoney(12.5, 'dollars')).toBe('12.50 DOLLARS')
    expect(formatMoney(12.5, '')).toBe('12.50 ')
  })
})

describe('formatMoneyList', () => {
  it('joins the currencies with ", "', () => {
    expect(
      formatMoneyList([
        { currencyCode: 'usd', amount: 10 },
        { currencyCode: 'eur', amount: 5.5 },
      ]),
    ).toBe('$10.00, €5.50')
  })

  it('shows a dash when there is nothing', () => {
    expect(formatMoneyList([])).toBe(NO_DATA)
    expect(NO_DATA).toBe('—')
  })
})

describe('formatDate', () => {
  it('formats a date-only value', () => {
    expect(formatDate('2026-11-29')).toBe('29 Nov 2026')
  })

  it('uses UTC, not the local time zone', () => {
    expect(formatDate('2026-11-29T23:30:00-05:00')).toBe('30 Nov 2026')
    expect(formatDate('2026-11-29T00:30:00+03:00')).toBe('28 Nov 2026')
  })

  it('shows a dash for null, undefined and text that is not a date', () => {
    expect(formatDate(null)).toBe('—')
    expect(formatDate(undefined)).toBe('—')
    expect(formatDate('soon')).toBe('—')
  })
})

describe('other helpers', () => {
  it('formats a plan price with two decimals', () => {
    expect(formatPlanPrice(30)).toBe('30.00')
    expect(formatPlanPrice(1234.5)).toBe('1,234.50')
  })

  it('names a guest', () => {
    expect(customerName(null)).toBe('Guest')
    expect(customerName('a@example.test')).toBe('a@example.test')
  })
})
