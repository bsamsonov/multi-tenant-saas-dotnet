// Display formatting for the pages. Amounts and dates come from the server as numbers and ISO strings.
import type { CurrencyAmount } from './pages/types.ts'

export const NO_DATA = '—'

/**
 * "$12.50"; Medusa sends lower-case codes. At least two decimals: the ledger and the reports carry cents, and a
 * zero-decimal currency such as JPY would otherwise show a 0.49 commission as 0. No maximum is set, so Intl raises
 * it to the currency's own precision (KWD shows 0.004). A code Intl rejects falls back to "12.50 XYZ".
 */
export function formatMoney(amount: number, currencyCode: string): string {
  const code = currencyCode.toUpperCase()
  try {
    return new Intl.NumberFormat('en', {
      style: 'currency',
      currency: code,
      minimumFractionDigits: 2,
    }).format(amount)
  } catch {
    return `${amount.toFixed(2)} ${code}`
  }
}

/** One amount per currency, joined with ", "; no amounts is "—". */
export function formatMoneyList(amounts: readonly CurrencyAmount[]): string {
  return amounts.length === 0 ? NO_DATA : amounts.map((a) => formatMoney(a.amount, a.currencyCode)).join(', ')
}

const dateFormat = new Intl.DateTimeFormat('en-GB', { dateStyle: 'medium', timeZone: 'UTC' })

/** "29 Nov 2026" in UTC; null, undefined or a value that is not a date is "—". */
export function formatDate(iso: string | null | undefined): string {
  if (iso === null || iso === undefined) {
    return NO_DATA
  }

  const time = Date.parse(iso)
  return Number.isNaN(time) ? NO_DATA : dateFormat.format(time)
}

const priceFormat = new Intl.NumberFormat('en', { minimumFractionDigits: 2, maximumFractionDigits: 2 })

/** A plan price: the plans list carries no currency, so only the number is shown. */
export function formatPlanPrice(monthlyPrice: number): string {
  return priceFormat.format(monthlyPrice)
}

/** A customer without an email (a guest checkout) is shown as "Guest". */
export function customerName(email: string | null): string {
  return email ?? 'Guest'
}
