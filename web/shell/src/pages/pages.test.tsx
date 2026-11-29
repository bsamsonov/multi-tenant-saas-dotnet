import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { useSessionApi } from '../session/SessionProvider.tsx'
import { useTenant } from '../tenant/TenantProvider.tsx'
import {
  abortable,
  calls,
  customerItem,
  customerList,
  customerProfile,
  deferred,
  fetchMock,
  moduleNotInPlan,
  ok,
  problem,
  renderApp,
  route,
  statement,
  summary,
  tenantOn,
  useFetchMock,
  user,
  type Handler,
} from '../test-harness.tsx'
import { periodQuery } from './PeriodPicker.tsx'

useFetchMock()

const main = () => screen.getByRole('main')
const switcher = () => screen.getByRole('navigation', { name: 'Modules' })
const at = (path: string) => window.history.replaceState(null, '', path)
const forbidden = () => new Response(null, { status: 403 })

const CUSTOMERS = 'GET /api/platform/crm/customers?limit=25&offset=0'
const customersUrl = (segment: string | null, offset: number) =>
  `GET /api/platform/crm/customers?${segment ? `segment=${segment}&` : ''}limit=25&offset=${offset}`
const SUMMARY = 'GET /api/platform/reports/summary'
const STATEMENT = 'GET /api/platform/billing/statement'

function Refresher() {
  const { refresh } = useTenant()
  return (
    <button type="button" onClick={() => void refresh()}>
      Refresh tenant
    </button>
  )
}

/** Asks the session who it is again: the way a tab learns that another tab switched the tenant. */
function SessionReloader() {
  const session = useSessionApi()
  return (
    <button type="button" onClick={() => void session.reload()}>
      Reload session
    </button>
  )
}

const tenantHeader = (init: RequestInit | undefined) => new Headers(init?.headers).get('X-OneBiz-Tenant') ?? ''

/** /bff/user for a user in two tenants: the first answer selects bakery-a, every later one bakery-b. */
function movingSession() {
  let calls = 0
  return () => ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: ++calls === 1 ? 'bakery-a' : 'bakery-b' })
}

function Upgrader({ planCode }: { planCode: string }) {
  const { changePlan } = useTenant()
  return (
    <button type="button" onClick={() => void changePlan(planCode)}>
      Change plan
    </button>
  )
}

/** Lets the pending promise callbacks and state updates settle. */
const settle = () => act(async () => undefined)

describe('periodQuery', () => {
  it.each([
    ['', ''],
    ['2026-10', '?period=2026-10'],
    ['2026-13', ''],
    ['2026-00', ''],
    ['26-10', ''],
    ['12026-10', ''],
    ['2026-1', ''],
    [' 2026-10', ''],
  ])('%j -> %j', (value, expected) => {
    expect(periodQuery(value)).toBe(expected)
  })
})

describe('Customers page', () => {
  it('shows the list and requests the first page of all customers', async () => {
    route({
      [CUSTOMERS]: () =>
        ok(
          customerList(
            [
              customerItem(1),
              customerItem(2, { email: null, hasAccount: false, segment: 'new', orderCount: 1, lastOrderAt: null, lifetimeValue: [] }),
              customerItem(3, {
                customerId: 'cus x',
                segment: 'vip',
                lifetimeValue: [
                  { currencyCode: 'usd', amount: 1000 },
                  { currencyCode: 'eur', amount: 5 },
                ],
              }),
            ],
            { total: 3 },
          ),
        ),
    })
    at('/crm')

    renderApp()

    const table = await screen.findByRole('table', { name: 'Customers' })
    expect(calls(CUSTOMERS)).toHaveLength(1)
    const rows = within(table).getAllByRole('row')
    expect(within(rows[1]!).getByRole('link', { name: 'customer1@example.test' })).toHaveAttribute('href', '/crm/cus_1')
    expect(rows[1]).toHaveTextContent('Repeat')
    expect(rows[1]).toHaveTextContent('$120.50')
    expect(rows[1]).toHaveTextContent('20 Nov 2026')
    expect(within(rows[2]!).getByRole('link', { name: 'Guest' })).toHaveAttribute('href', '/crm/cus_2')
    expect(rows[2]).toHaveTextContent('—')
    expect(within(rows[3]!).getByRole('link')).toHaveAttribute('href', '/crm/cus%20x')
    expect(rows[3]).toHaveTextContent('$1,000.00, €5.00')
    expect(rows[3]).toHaveTextContent('VIP')
    expect(within(main()).getByText('Total: 3')).toBeInTheDocument()
    expect(within(main()).getByRole('button', { name: 'All' })).toHaveAttribute('aria-pressed', 'true')
    expect(within(main()).getByRole('button', { name: 'VIP' })).toHaveAttribute('aria-pressed', 'false')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('says so when there are no customers', async () => {
    route({ [CUSTOMERS]: () => ok(customerList([])) })
    at('/crm')

    renderApp()

    expect(await screen.findByText('No customers found.')).toBeInTheDocument()
  })

  it('filters by segment and resets the offset to 0', async () => {
    const u = userEvent.setup()
    const page = (n: number) => Array.from({ length: 25 }, (_, i) => customerItem(n * 100 + i))
    route({
      [CUSTOMERS]: () => ok(customerList(page(0), { total: 60 })),
      [customersUrl(null, 25)]: () => ok(customerList(page(1), { total: 60, offset: 25 })),
      [customersUrl('vip', 0)]: () => ok(customerList([customerItem(9, { segment: 'vip' })], { total: 1 })),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('table', { name: 'Customers' })

    await u.click(within(main()).getByRole('button', { name: 'Next' }))
    expect(await screen.findByRole('link', { name: 'customer100@example.test' })).toBeInTheDocument()

    await u.click(within(main()).getByRole('button', { name: 'VIP' }))

    expect(await screen.findByRole('link', { name: 'customer9@example.test' })).toBeInTheDocument()
    expect(calls(customersUrl('vip', 0))).toHaveLength(1)
    expect(within(main()).getByRole('button', { name: 'VIP' })).toHaveAttribute('aria-pressed', 'true')
    expect(within(main()).getByRole('button', { name: 'All' })).toHaveAttribute('aria-pressed', 'false')
    expect(within(main()).getByRole('button', { name: 'Previous' })).toBeDisabled()
    expect(within(main()).getByRole('button', { name: 'Next' })).toBeDisabled()
  })

  it('keeps the DOM node of a customer that moves to another row after a segment change', async () => {
    const u = userEvent.setup()
    const vip = deferred()
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1), customerItem(2)], { total: 2 })),
      [customersUrl('vip', 0)]: () => vip.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('table', { name: 'Customers' })
    await u.click(within(main()).getByRole('button', { name: 'VIP' }))
    const link = screen.getByRole('link', { name: 'customer2@example.test' })
    act(() => link.focus())
    expect(link).toHaveFocus()

    await act(async () => vip.resolve(ok(customerList([customerItem(2, { segment: 'vip' })], { total: 1 }))))

    const rows = within(await screen.findByRole('table', { name: 'Customers' })).getAllByRole('row')
    expect(rows).toHaveLength(2)
    expect(within(rows[1]!).getByRole('link', { name: 'customer2@example.test' })).toBe(link)
    expect(link).toHaveFocus()
  })

  it('pages with Previous and Next and disables them at the ends', async () => {
    const u = userEvent.setup()
    const page = (n: number, count: number) => Array.from({ length: count }, (_, i) => customerItem(n * 100 + i))
    route({
      [CUSTOMERS]: () => ok(customerList(page(0, 25), { total: 30 })),
      [customersUrl(null, 25)]: () => ok(customerList(page(1, 5), { total: 30, offset: 25 })),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('table', { name: 'Customers' })
    const previous = () => within(main()).getByRole('button', { name: 'Previous' })
    const next = () => within(main()).getByRole('button', { name: 'Next' })
    expect(previous()).toBeDisabled()
    expect(next()).toBeEnabled()

    await u.click(next())

    expect(await screen.findByRole('link', { name: 'customer100@example.test' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'customer0@example.test' })).not.toBeInTheDocument()
    expect(next()).toBeDisabled()
    expect(previous()).toBeEnabled()

    await u.click(previous())

    expect(await screen.findByRole('link', { name: 'customer0@example.test' })).toBeInTheDocument()
    expect(previous()).toBeDisabled()
  })

  it('moves to the last page that exists when the segment shrank below the offset', async () => {
    const u = userEvent.setup()
    let shrunk = false
    route({
      [CUSTOMERS]: () => (shrunk ? ok(customerList([customerItem(1)], { total: 1 })) : ok(customerList([customerItem(0)], { total: 40 }))),
      [customersUrl(null, 25)]: () => ((shrunk = true), ok(customerList([], { total: 25, offset: 25 }))),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer0@example.test' })

    await u.click(within(main()).getByRole('button', { name: 'Next' }))

    expect(await screen.findByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    await settle()
    expect(calls(customersUrl(null, 25))).toHaveLength(1)
    expect(calls(CUSTOMERS)).toHaveLength(2)
    expect(calls(customersUrl(null, 50))).toHaveLength(0)
    expect(within(main()).getByRole('button', { name: 'Previous' })).toBeDisabled()
  })

  it('goes to the last page that exists, not to the first, when the total is above 0', async () => {
    const u = userEvent.setup()
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(0)], { total: 80 })),
      [customersUrl(null, 25)]: () => ok(customerList([customerItem(1)], { total: 80, offset: 25 })),
      [customersUrl(null, 50)]: () => ok(customerList([], { total: 30, offset: 50 })),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer0@example.test' })
    await u.click(within(main()).getByRole('button', { name: 'Next' }))
    await screen.findByRole('link', { name: 'customer1@example.test' })
    expect(calls(customersUrl(null, 25))).toHaveLength(1)

    await u.click(within(main()).getByRole('button', { name: 'Next' }))

    await waitFor(() => expect(calls(customersUrl(null, 25))).toHaveLength(2))
    expect(await screen.findByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    await settle()
    expect(calls(customersUrl(null, 50))).toHaveLength(1)
    expect(calls(customersUrl(null, 25))).toHaveLength(2)
    expect(calls(CUSTOMERS)).toHaveLength(1)
  })

  it('shows the empty text and offset 0 when nothing is left', async () => {
    const u = userEvent.setup()
    let empty = false
    route({
      [CUSTOMERS]: () => (empty ? ok(customerList([], { total: 0 })) : ok(customerList([customerItem(0)], { total: 40 }))),
      [customersUrl(null, 25)]: () => ((empty = true), ok(customerList([], { total: 0, offset: 25 }))),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer0@example.test' })

    await u.click(within(main()).getByRole('button', { name: 'Next' }))

    expect(await screen.findByText('No customers found.')).toBeInTheDocument()
    await settle()
    expect(calls(CUSTOMERS)).toHaveLength(2)
    expect(calls(customersUrl(null, 25))).toHaveLength(1)
  })

  it('keeps the old rows, marked busy, while the next page loads', async () => {
    const u = userEvent.setup()
    const second = deferred()
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1)], { total: 40 })),
      [customersUrl(null, 25)]: () => second.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer1@example.test' })
    const section = main().querySelector('section')!
    expect(section).toHaveAttribute('aria-busy', 'false')

    await u.click(within(main()).getByRole('button', { name: 'Next' }))

    expect(screen.getByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    expect(section).toHaveAttribute('aria-busy', 'true')
    await act(async () => second.resolve(ok(customerList([customerItem(2)], { total: 40, offset: 25 }))))
    expect(await screen.findByRole('link', { name: 'customer2@example.test' })).toBeInTheDocument()
    expect(section).toHaveAttribute('aria-busy', 'false')
  })

  it.each([
    ['a tenant admin only', () => forbidden(), 'Only a tenant admin can see customers.', false],
    ['too many requests', () => problem(429), 'Too many requests. Try again in a minute.', true],
    ['a server error', () => problem(500), 'Could not load customers.', true],
  ] as const)('shows the message for %s', async (_name, reply, text, retry) => {
    route({ [CUSTOMERS]: reply })
    at('/crm')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent(text)
    expect(screen.queryByRole('button', { name: 'Try again' }) !== null).toBe(retry)
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
    await settle()
    expect(calls(CUSTOMERS)).toHaveLength(1) // no retry loop
  })

  it('loads again on Try again', async () => {
    let fail = true
    route({ [CUSTOMERS]: () => (fail ? problem(500) : ok(customerList([customerItem(1)]))) })
    at('/crm')
    const u = userEvent.setup()
    renderApp()
    await screen.findByRole('alert')
    fail = false

    await u.click(screen.getByRole('button', { name: 'Try again' }))

    expect(await screen.findByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(calls(CUSTOMERS)).toHaveLength(2)
  })

  it('treats a payload of the wrong shape as an error', async () => {
    route({ [CUSTOMERS]: () => ok({ customers: 'many' }) })
    at('/crm')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load customers.')
  })

  it('shows nothing extra when the session expired (401)', async () => {
    route({ [CUSTOMERS]: () => new Response(null, { status: 401 }) })
    at('/crm')

    renderApp()
    await settle()
    await waitFor(() => expect(calls(CUSTOMERS)).toHaveLength(1))
    await settle()

    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
  })
})

describe('Customer profile page', () => {
  it('shows the profile and the orders, and links back to Customers', async () => {
    route({ 'GET /api/platform/crm/customers/cus_1': () => ok(customerProfile()) })
    at('/crm/cus_1')

    renderApp()

    const table = await screen.findByRole('table', { name: 'Orders' })
    expect(screen.getByRole('link', { name: 'Back to customers' })).toHaveAttribute('href', '/crm')
    expect(within(switcher()).getByRole('link', { name: 'Customers' })).toHaveAttribute('aria-current', 'page')
    const facts = main().querySelector('dl')!
    expect(facts).toHaveTextContent('customer1@example.test')
    expect(facts).toHaveTextContent('Repeat')
    expect(facts).toHaveTextContent('AccountYes')
    expect(facts).toHaveTextContent('First order1 Feb 2026')
    expect(facts).toHaveTextContent('Last order20 Nov 2026')
    expect(facts).toHaveTextContent('$120.50')
    const rows = within(table).getAllByRole('row')
    expect(rows[1]).toHaveTextContent('#1001')
    expect(rows[1]).toHaveTextContent('1 Feb 2026')
    expect(rows[1]).toHaveTextContent('$50.00')
    expect(rows[1]).toHaveTextContent('Captured')
    expect(rows[1]).toHaveTextContent('$50.00 on 1 Feb 2026')
    expect(rows[2]).toHaveTextContent('#1002')
    expect(rows[2]).toHaveTextContent('$70.50')
    expect(rows[2]).toHaveTextContent('Awaiting payment')
    expect(rows[2]).toHaveTextContent('—')
  })

  it('escapes the id in the request', async () => {
    route({
      'GET /api/platform/crm/customers/cus%20x': () => ok(customerProfile({ customerId: 'cus x' })),
    })
    at('/crm/cus%20x')

    renderApp()

    await screen.findByRole('table', { name: 'Orders' })
    expect(calls('GET /api/platform/crm/customers/cus%20x')).toHaveLength(1)
  })

  it('escapes a slash in the id', async () => {
    route({ 'GET /api/platform/crm/customers/a%2Fb': () => ok(customerProfile({ customerId: 'a/b', orders: [] })) })
    at('/crm/a%2Fb')

    renderApp()

    expect(await screen.findByText('No orders yet.')).toBeInTheDocument()
  })

  it('shows a guest without an account', async () => {
    route({
      'GET /api/platform/crm/customers/cus_2': () =>
        ok(customerProfile({ customerId: 'cus_2', email: null, hasAccount: false, firstOrderAt: null, lastOrderAt: null, orders: [], lifetimeValue: [] })),
    })
    at('/crm/cus_2')

    renderApp()

    await screen.findByText('No orders yet.')
    const facts = main().querySelector('dl')!
    expect(facts).toHaveTextContent('Guest')
    expect(facts).toHaveTextContent('AccountNo')
    expect(facts).toHaveTextContent('First order—')
  })

  it('says Customer not found for a 404 and links back to Customers', async () => {
    route({
      'GET /api/platform/crm/customers/cus_missing': () => problem(404, { title: 'Customer not found' }),
    })
    at('/crm/cus_missing')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Customer not found.')
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
    expect(within(main()).getByRole('link', { name: 'Back to customers' })).toHaveAttribute('href', '/crm')
  })

  it('shows Page not found for a malformed escape and for a deeper path', async () => {
    route()
    at('/crm/%E0%A4%A')
    renderApp()
    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
  })

  it('shows Page not found for /crm/a/b', async () => {
    route()
    at('/crm/a/b')
    renderApp()
    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
    expect(within(switcher()).queryByRole('link', { current: 'page' })).not.toBeInTheDocument()
  })

  it('shows the forbidden text for a user who is not a tenant admin', async () => {
    route({ 'GET /api/platform/crm/customers/cus_1': () => forbidden() })
    at('/crm/cus_1')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Only a tenant admin can see this customer.')
  })

  it('opens another customer with its own request and does not show the previous profile', async () => {
    const u = userEvent.setup()
    const second = deferred()
    route({
      'GET /api/platform/crm/customers/cus_1': () => ok(customerProfile()),
      'GET /api/platform/crm/customers/cus_2': () => second.promise,
      [SUMMARY]: () =>
        ok(summary({ topCustomers: [{ customerId: 'cus_2', email: 'two@example.test', currency: 'usd', revenue: 1, orders: 1 }] })),
    })
    at('/reports')
    renderApp()
    await u.click(await screen.findByRole('link', { name: 'two@example.test' }))

    expect(window.location.pathname).toBe('/crm/cus_2')
    expect(screen.queryByRole('table', { name: 'Orders' })).not.toBeInTheDocument()
    await act(async () => second.resolve(ok(customerProfile({ customerId: 'cus_2', email: 'two@example.test' }))))
    expect(await screen.findByRole('table', { name: 'Orders' })).toBeInTheDocument()
  })
})

describe('Reports page', () => {
  it('shows the summary, the daily table and the top customers', async () => {
    route({
      [SUMMARY]: () =>
        ok(
          summary({
            topCustomers: [
              { customerId: 'cus_1', email: 'customer1@example.test', currency: 'usd', revenue: 200, orders: 2 },
              { customerId: 'cus x', email: null, currency: 'eur', revenue: 50, orders: 1 },
            ],
          }),
        ),
    })
    at('/reports')

    renderApp()

    const summaryTable = await screen.findByRole('table', { name: 'Summary by currency' })
    expect(within(summaryTable).getAllByRole('row')[1]).toHaveTextContent('USD3$300.00$250.00$5.00$245.00')
    const daily = screen.getByRole('table', { name: 'Daily' })
    expect(within(daily).getAllByRole('row')[1]).toHaveTextContent('3 Nov 2026USD2$150.00')
    const top = screen.getByRole('table', { name: 'Top customers' })
    const rows = within(top).getAllByRole('row')
    expect(within(rows[1]!).getByRole('link', { name: 'customer1@example.test' })).toHaveAttribute('href', '/crm/cus_1')
    expect(rows[1]).toHaveTextContent('$200.00')
    expect(within(rows[2]!).getByRole('link', { name: 'Guest' })).toHaveAttribute('href', '/crm/cus%20x')
    expect(rows[2]).toHaveTextContent('€50.00')
    expect(main()).toHaveTextContent('Showing 2026-11.')
    expect(main()).toHaveTextContent('Generated 29 Nov 2026.')
    expect(calls(SUMMARY)).toHaveLength(1)
    expect(screen.getByLabelText('Period')).toHaveValue('')
  })

  it('says so when the period has no orders', async () => {
    route({ [SUMMARY]: () => ok(summary({ currencies: [], daily: [], topCustomers: [] })) })
    at('/reports')

    renderApp()

    expect(await screen.findByText('No orders in this period.')).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('sends a chosen period and goes back to the default when it is cleared', async () => {
    route({
      [SUMMARY]: () => ok(summary()),
      [`${SUMMARY}?period=2026-10`]: () => ok(summary({ period: '2026-10' })),
    })
    at('/reports')
    renderApp()
    await screen.findByText(/Showing 2026-11/)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })

    expect(await screen.findByText(/Showing 2026-10/)).toBeInTheDocument()
    expect(calls(`${SUMMARY}?period=2026-10`)).toHaveLength(1)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '' } })

    expect(await screen.findByText(/Showing 2026-11/)).toBeInTheDocument()
    expect(calls(SUMMARY)).toHaveLength(2)
  })

  it('shows the server text of a 400 and the format text when the server sent none', async () => {
    route({
      [SUMMARY]: () => ok(summary()),
      [`${SUMMARY}?period=2026-10`]: () =>
        problem(400, { title: 'Validation', errors: { period: ['Period is not valid.'] } }),
      [`${SUMMARY}?period=2026-09`]: () => problem(400),
    })
    at('/reports')
    renderApp()
    await screen.findByText(/Showing 2026-11/)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })
    expect(await screen.findByRole('alert')).toHaveTextContent('Period is not valid.')

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-09' } })
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Period must be in YYYY-MM format.'))
  })

  it.each([
    ['a tenant admin only', () => forbidden(), 'Only a tenant admin can see reports.'],
    ['too many requests', () => problem(429), 'Too many requests. Try again in a minute.'],
    ['a server error', () => problem(500), 'Could not load reports.'],
  ] as const)('shows the message for %s', async (_name, reply, text) => {
    route({ [SUMMARY]: reply })
    at('/reports')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent(text)
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
  })
})

describe('Billing page', () => {
  it('shows the subscription, the totals and the entries', async () => {
    route({ [STATEMENT]: () => ok(statement()) })
    at('/billing')

    renderApp()

    const totals = await screen.findByRole('table', { name: 'Commission by currency' })
    expect(main()).toHaveTextContent('Showing 2026-11.')
    expect(main()).toHaveTextContent('Plan pro, 30.00 per month.')
    expect(within(totals).getAllByRole('row')[1]).toHaveTextContent('USD$200.00$4.002')
    const entries = screen.getByRole('table', { name: 'Commission entries' })
    const rows = within(entries).getAllByRole('row')
    expect(rows[1]).toHaveTextContent('3 Nov 2026order_1$150.002%$3.00')
    expect(rows[2]).toHaveTextContent('5 Nov 2026order_2$50.002%$1.00')
    expect(calls(STATEMENT)).toHaveLength(1)
  })

  it('shows a tenant without a subscription and without entries', async () => {
    route({ [STATEMENT]: () => ok(statement({ subscription: null, commissions: [], entries: [] })) })
    at('/billing')

    renderApp()

    expect(await screen.findByText('No active subscription')).toBeInTheDocument()
    expect(screen.getByText('No commission entries in this period.')).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('sends a chosen period', async () => {
    route({
      [STATEMENT]: () => ok(statement()),
      [`${STATEMENT}?period=2026-10`]: () => ok(statement({ period: '2026-10' })),
    })
    at('/billing')
    renderApp()
    await screen.findByText(/Showing 2026-11/)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })

    expect(await screen.findByText(/Showing 2026-10/)).toBeInTheDocument()
    expect(calls(`${STATEMENT}?period=2026-10`)).toHaveLength(1)
  })

  it('replaces the rows when the month changes even if the ledger repeats a payment id', async () => {
    const entry = (paymentId: string, orderId: string, capturedAt: string) => ({
      ...statement().entries[0]!,
      paymentId,
      orderId,
      capturedAt,
    })
    route({
      [STATEMENT]: () =>
        ok(statement({ entries: [entry('pay_P', 'order_a', '2026-11-03T12:00:00+00:00'), entry('pay_P', 'order_b', '2026-11-04T12:00:00+00:00')] })),
      [`${STATEMENT}?period=2026-10`]: () =>
        ok(statement({ period: '2026-10', entries: [entry('pay_Q', 'order_q', '2026-10-05T12:00:00+00:00')] })),
    })
    at('/billing')
    renderApp()
    const before = await screen.findByRole('table', { name: 'Commission entries' })
    expect(within(before).getAllByRole('row')).toHaveLength(3)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })

    await screen.findByText(/Showing 2026-10/)
    const rows = within(screen.getByRole('table', { name: 'Commission entries' })).getAllByRole('row')
    expect(rows).toHaveLength(2)
    expect(rows[1]).toHaveTextContent('order_q')
  })

  it('shows the format text for a 400 without a message', async () => {
    route({ [STATEMENT]: () => problem(400) })
    at('/billing')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Period must be in YYYY-MM format.')
  })

  it('shows the server text of a 400', async () => {
    route({
      [STATEMENT]: () => problem(400, { errors: { period: ['Period must be in YYYY-MM format (server).'] } }),
    })
    at('/billing')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Period must be in YYYY-MM format (server).')
  })

  it('shows the forbidden text for a user who is not a tenant admin (no retry)', async () => {
    route({ [STATEMENT]: () => forbidden() })
    at('/billing')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Only a tenant admin can see the billing statement.')
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
    await settle()
    expect(calls(STATEMENT)).toHaveLength(1)
  })

  it('shows a retry for a server error', async () => {
    route({ [STATEMENT]: () => problem(500) })
    at('/billing')

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the billing statement.')
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument()
  })
})

describe('Dashboard', () => {
  const dashboardHandlers = (): Record<string, Handler> => ({
    'GET /api/platform/crm/customers?limit=1': () => ok(customerList([customerItem(1)], { total: 6 })),
    [STATEMENT]: () => ok(statement()),
    [SUMMARY]: () => ok(summary()),
  })

  it('on Pro shows every card with its own data', async () => {
    route(dashboardHandlers())
    at('/')

    renderApp()

    const plan = await screen.findByRole('region', { name: 'Plan' })
    expect(plan).toHaveTextContent('Pro')
    expect(plan).toHaveTextContent('30.00 per month')
    expect(within(plan).getByRole('link', { name: 'Billing details' })).toHaveAttribute('href', '/billing')
    const customers = screen.getByRole('region', { name: 'Customers' })
    await within(customers).findByText('6 in total')
    expect(customers).toHaveTextContent('New 3, Repeat 2, VIP 1')
    expect(within(customers).getByRole('link', { name: 'All customers' })).toHaveAttribute('href', '/crm')
    const commission = screen.getByRole('region', { name: 'Commission this month' })
    expect(await within(commission).findByText('Captured $200.00, commission $4.00')).toBeInTheDocument()
    const sales = screen.getByRole('region', { name: 'Sales this month' })
    expect(await within(sales).findByText('3 orders, revenue $250.00, net $245.00')).toBeInTheDocument()
    expect(calls(SUMMARY)).toHaveLength(1)
  })

  it('on Free sends no reports request and shows the teaser with a link to Reports', async () => {
    route(dashboardHandlers(), 'free')
    at('/')

    renderApp()

    const sales = await screen.findByRole('region', { name: 'Sales this month' })
    expect(within(sales).getByText('Sales reports are available on Pro.')).toBeInTheDocument()
    expect(within(sales).getByRole('link', { name: 'Go to Reports' })).toHaveAttribute('href', '/reports')
    const plan = screen.getByRole('region', { name: 'Plan' })
    expect(plan).toHaveTextContent('Free')
    await within(screen.getByRole('region', { name: 'Customers' })).findByText('6 in total')
    expect(calls(SUMMARY)).toHaveLength(0)
  })

  it('does not hide the other cards when one fails', async () => {
    route({ ...dashboardHandlers(), [STATEMENT]: () => problem(500) })
    at('/')

    renderApp()

    const commission = await screen.findByRole('region', { name: 'Commission this month' })
    expect(await within(commission).findByRole('alert')).toHaveTextContent('Could not load the commission.')
    expect(within(commission).getByRole('button', { name: 'Try again' })).toBeInTheDocument()
    expect(await screen.findByText('3 orders, revenue $250.00, net $245.00')).toBeInTheDocument()
    expect(await screen.findByText('6 in total')).toBeInTheDocument()
  })

  it('shows the forbidden text in each card for a user who is not a tenant admin', async () => {
    route({
      'GET /api/platform/crm/customers?limit=1': () => forbidden(),
      [STATEMENT]: () => forbidden(),
      [SUMMARY]: () => forbidden(),
    })
    at('/')

    renderApp()

    expect(await screen.findByText('Only a tenant admin can see customers.')).toBeInTheDocument()
    expect(await screen.findByText('Only a tenant admin can see the commission.')).toBeInTheDocument()
    expect(await screen.findByText('Only a tenant admin can see sales.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
  })

  it('shows a retry per card on a failed load and reloads only that card', async () => {
    const u = userEvent.setup()
    let fail = true
    route({ ...dashboardHandlers(), [SUMMARY]: () => (fail ? problem(500) : ok(summary())) })
    at('/')
    renderApp()
    const sales = await screen.findByRole('region', { name: 'Sales this month' })
    await within(sales).findByRole('alert')
    fail = false

    await u.click(within(sales).getByRole('button', { name: 'Try again' }))

    expect(await within(sales).findByText('3 orders, revenue $250.00, net $245.00')).toBeInTheDocument()
    expect(calls(SUMMARY)).toHaveLength(2)
    expect(calls(STATEMENT)).toHaveLength(1)
  })
})

describe('concurrency 1: only the latest request writes', () => {
  it('shows the last segment clicked when the answers arrive in reverse order', async () => {
    const u = userEvent.setup()
    const replies: Record<string, ReturnType<typeof abortable>> = {}
    const reply =
      (name: string): Handler =>
      (init) =>
        (replies[name] = abortable(init)).promise
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1)])),
      [customersUrl('new', 0)]: reply('new'),
      [customersUrl('repeat', 0)]: reply('repeat'),
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer1@example.test' })

    await u.click(within(main()).getByRole('button', { name: 'New' }))
    await u.click(within(main()).getByRole('button', { name: 'Repeat' }))
    expect(replies.new!.signal!.aborted).toBe(true)
    await act(async () => replies.repeat!.resolve(ok(customerList([customerItem(22)]))))
    await act(async () => replies.new!.resolve(ok(customerList([customerItem(11)]))))

    expect(await screen.findByRole('link', { name: 'customer22@example.test' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'customer11@example.test' })).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('drops a late answer even when the fetch ignores the abort signal', async () => {
    const u = userEvent.setup()
    const first = deferred()
    const second = deferred()
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1)])),
      [customersUrl('new', 0)]: () => first.promise,
      [customersUrl('vip', 0)]: () => second.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer1@example.test' })

    await u.click(within(main()).getByRole('button', { name: 'New' }))
    await u.click(within(main()).getByRole('button', { name: 'VIP' }))
    await act(async () => second.resolve(ok(customerList([customerItem(22)]))))
    await act(async () => first.resolve(ok(customerList([customerItem(11)]))))

    expect(await screen.findByRole('link', { name: 'customer22@example.test' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'customer11@example.test' })).not.toBeInTheDocument()
  })

  it('shows the last period chosen when the answers arrive in reverse order', async () => {
    const first = deferred()
    const second = deferred()
    route({
      [SUMMARY]: () => ok(summary()),
      [`${SUMMARY}?period=2026-09`]: () => first.promise,
      [`${SUMMARY}?period=2026-10`]: () => second.promise,
    })
    at('/reports')
    renderApp()
    await screen.findByText(/Showing 2026-11/)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-09' } })
    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })
    await act(async () => second.resolve(ok(summary({ period: '2026-10' }))))
    await act(async () => first.resolve(ok(summary({ period: '2026-09' }))))

    expect(await screen.findByText(/Showing 2026-10/)).toBeInTheDocument()
    expect(screen.queryByText(/Showing 2026-09/)).not.toBeInTheDocument()
  })

  it('never shows an aborted request as an error', async () => {
    const replies: ReturnType<typeof abortable>[] = []
    route({
      [SUMMARY]: () => ok(summary()),
      [`${SUMMARY}?period=2026-09`]: (init) => {
        const r = abortable(init)
        replies.push(r)
        return r.promise
      },
      [`${SUMMARY}?period=2026-10`]: () => ok(summary({ period: '2026-10' })),
    })
    at('/reports')
    renderApp()
    await screen.findByText(/Showing 2026-11/)

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-09' } })
    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })
    await settle()

    expect(replies[0]!.signal!.aborted).toBe(true)
    expect(await screen.findByText(/Showing 2026-10/)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('does not show an old error for a new request that has the same parameters', async () => {
    const october = deferred()
    const again = deferred()
    let defaults = 0
    route({
      [SUMMARY]: () => (++defaults === 1 ? problem(429) : again.promise),
      [`${SUMMARY}?period=2026-10`]: () => october.promise,
    })
    at('/reports')
    renderApp()
    expect(await screen.findByRole('alert')).toHaveTextContent('Too many requests')
    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })
    await settle()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '' } })
    await settle()

    expect(calls(SUMMARY)).toHaveLength(2)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
    await act(async () => again.resolve(ok(summary())))
    expect(await screen.findByText(/Showing 2026-11/)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('marks older data busy while a newer request runs', async () => {
    const reply = deferred()
    route({ [SUMMARY]: () => ok(summary()), [`${SUMMARY}?period=2026-10`]: () => reply.promise })
    at('/reports')
    renderApp()
    await screen.findByText(/Showing 2026-11/)
    const section = main().querySelector('section')!

    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })

    expect(section).toHaveAttribute('aria-busy', 'true')
    expect(screen.getByText(/Showing 2026-11/)).toBeInTheDocument()
    await act(async () => reply.resolve(ok(summary({ period: '2026-10' }))))
    await waitFor(() => expect(section).toHaveAttribute('aria-busy', 'false'))
  })
})

describe('concurrency 2: unmount aborts and writes nothing', () => {
  it('aborts the request on a route change and does not warn when the answer arrives later', async () => {
    const u = userEvent.setup()
    const error = vi.spyOn(console, 'error').mockImplementation(() => undefined)
    const late = deferred()
    let signal: AbortSignal | null | undefined
    route({
      [SUMMARY]: (init) => {
        signal = init?.signal
        return late.promise // ignores the abort, like an already-resolved mock
      },
      [STATEMENT]: () => ok(statement()),
    })
    at('/reports')
    renderApp()
    await waitFor(() => expect(calls(SUMMARY)).toHaveLength(1))

    await u.click(within(switcher()).getByRole('link', { name: 'Billing' }))
    await screen.findByRole('heading', { name: 'Billing' })
    expect(signal?.aborted).toBe(true)
    await act(async () => late.resolve(ok(summary())))
    await settle()

    expect(screen.queryByRole('table', { name: 'Summary by currency' })).not.toBeInTheDocument()
    expect(error).not.toHaveBeenCalled()
    error.mockRestore()
  })

  it('does not write after unmount when a failure arrives later', async () => {
    const u = userEvent.setup()
    const error = vi.spyOn(console, 'error').mockImplementation(() => undefined)
    const late = deferred()
    route({ [SUMMARY]: () => late.promise, [STATEMENT]: () => ok(statement()) })
    at('/reports')
    renderApp()
    await waitFor(() => expect(calls(SUMMARY)).toHaveLength(1))

    await u.click(within(switcher()).getByRole('link', { name: 'Billing' }))
    await screen.findByRole('heading', { name: 'Billing' })
    await act(async () => late.resolve(problem(500)))
    await settle()

    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(error).not.toHaveBeenCalled()
    error.mockRestore()
  })
})

describe('concurrency 3: effects depend on primitives only', () => {
  it('does not refetch any page when a background refresh returns the same slug and plan', async () => {
    const u = userEvent.setup()
    route({
      'GET /api/platform/crm/customers?limit=1': () => ok(customerList([customerItem(1)], { total: 6 })),
      [STATEMENT]: () => ok(statement()),
      [SUMMARY]: () => ok(summary()),
    })
    at('/')
    renderApp(<Refresher />)
    await screen.findByText('3 orders, revenue $250.00, net $245.00')
    await screen.findByText('6 in total')
    await screen.findByText('Captured $200.00, commission $4.00')
    const before = fetchMock.mock.calls.length

    await u.click(screen.getByRole('button', { name: 'Refresh tenant' }))
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    await settle()

    const pageCalls = fetchMock.mock.calls.slice(before).map(([input]) => String(input))
    expect(pageCalls.sort()).toEqual(['/api/platform/plans', '/api/platform/tenant'])
  })

  it.each([
    ['/crm', CUSTOMERS, customerList([customerItem(1)])],
    ['/reports', SUMMARY, summary()],
    ['/billing', STATEMENT, statement()],
    ['/crm/cus_1', 'GET /api/platform/crm/customers/cus_1', customerProfile()],
  ] as const)('keeps the %s page from refetching on a background refresh', async (path, key, payload) => {
    const u = userEvent.setup()
    route({ [key]: () => ok(payload) })
    at(path)
    renderApp(<Refresher />)
    await waitFor(() => expect(calls(key)).toHaveLength(1))
    await settle()

    await u.click(screen.getByRole('button', { name: 'Refresh tenant' }))
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    await settle()

    expect(calls(key)).toHaveLength(1)
  })
})

describe('concurrency 4: page state belongs to one tenant', () => {
  it('drops the data of the old tenant and never stores its late answer', async () => {
    const u = userEvent.setup()
    const slow = deferred()
    let summaryCalls = 0
    route({
      'GET /bff/user': movingSession(),
      'GET /api/platform/tenant': (init) => ok(tenantOn('pro', tenantHeader(init))),
      [SUMMARY]: () => (++summaryCalls === 1 ? slow.promise : ok(summary({ period: '2026-10' }))),
    })
    at('/reports')
    renderApp(<SessionReloader />)
    await waitFor(() => expect(summaryCalls).toBe(1))

    await u.click(screen.getByRole('button', { name: 'Reload session' }))
    expect(await screen.findByText(/Showing 2026-10/)).toBeInTheDocument()
    await act(async () => slow.resolve(ok(summary({ period: '2026-09' }))))
    await settle()

    expect(summaryCalls).toBe(2)
    expect(screen.getByText(/Showing 2026-10/)).toBeInTheDocument()
    expect(screen.queryByText(/Showing 2026-09/)).not.toBeInTheDocument()
  })

  it('remounts the page: the picker of the old tenant starts empty again', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': movingSession(),
      'GET /api/platform/tenant': (init) => ok(tenantOn('pro', tenantHeader(init))),
      [SUMMARY]: () => ok(summary()),
      [`${SUMMARY}?period=2026-10`]: () => ok(summary({ period: '2026-10' })),
    })
    at('/reports')
    renderApp(<SessionReloader />)
    await screen.findByText(/Showing 2026-11/)
    fireEvent.change(screen.getByLabelText('Period'), { target: { value: '2026-10' } })
    await screen.findByText(/Showing 2026-10/)

    await u.click(screen.getByRole('button', { name: 'Reload session' }))

    await waitFor(() => expect(screen.getByLabelText('Period')).toHaveValue(''))
    expect(await screen.findByText(/Showing 2026-11/)).toBeInTheDocument()
  })
})

describe('concurrency 5: a denial is applied once and does not loop', () => {
  it('shows the upgrade prompt and calls the reports API once when the refresh returns the same plan', async () => {
    route({ [SUMMARY]: () => moduleNotInPlan('reports', 'pro') }, 'pro')
    at('/reports')

    renderApp()

    expect(await screen.findByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2)) // the background refresh
    await settle()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
    expect(screen.getByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()
    expect(within(switcher()).getByLabelText('Available on Pro')).toBeInTheDocument()
  })

  it('does the same for a denial of Customers and of Billing', async () => {
    route({ [CUSTOMERS]: () => moduleNotInPlan('crm', 'growth') }, 'free')
    at('/crm')

    renderApp()

    expect(await screen.findByRole('button', { name: 'Upgrade to Growth' })).toBeInTheDocument()
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    await settle()
    expect(calls(CUSTOMERS)).toHaveLength(1)
  })

  it('shows the teaser on the dashboard when the reports API denies a plan that lists reports', async () => {
    route(
      {
        'GET /api/platform/crm/customers?limit=1': () => ok(customerList([], { total: 0 })),
        [STATEMENT]: () => ok(statement()),
        [SUMMARY]: () => moduleNotInPlan('reports', 'pro'),
      },
      'pro',
    )
    at('/')

    renderApp()

    expect(await screen.findByText('Sales reports are available on Pro.')).toBeInTheDocument()
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
  })

  it('clears the denial when a refresh brings another plan code', async () => {
    const u = userEvent.setup()
    let tenantCalls = 0
    let denied = true
    route(
      {
        'GET /api/platform/tenant': () => ok(tenantOn(++tenantCalls < 3 ? 'free' : 'growth')),
        [CUSTOMERS]: () => (denied ? moduleNotInPlan('crm', 'growth') : ok(customerList([customerItem(1)]))),
      },
      'free',
    )
    at('/crm')
    renderApp(<Refresher />)
    await screen.findByRole('button', { name: 'Upgrade to Growth' })
    await waitFor(() => expect(tenantCalls).toBe(2)) // the refresh after the denial: same plan, denial kept
    await settle()
    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeInTheDocument()
    denied = false

    await u.click(screen.getByRole('button', { name: 'Refresh tenant' }))

    expect(await screen.findByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    expect(calls(CUSTOMERS)).toHaveLength(2)
  })

  it('clears the denial on a plan change from the prompt', async () => {
    const u = userEvent.setup()
    let denied = true
    route(
      {
        [CUSTOMERS]: () => (denied ? moduleNotInPlan('crm', 'growth') : ok(customerList([customerItem(1)]))),
        'POST /api/platform/subscription': () => ok(tenantOn('growth')),
      },
      'free',
    )
    at('/crm')
    renderApp()
    await screen.findByRole('button', { name: 'Upgrade to Growth' })
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    denied = false

    await u.click(screen.getByRole('button', { name: 'Upgrade to Growth' }))

    expect(await screen.findByRole('link', { name: 'customer1@example.test' })).toBeInTheDocument()
    expect(calls(CUSTOMERS)).toHaveLength(2)
  })
})

describe('concurrency 5b: an explicit retry after a stale denial', () => {
  it('clears the denial when "Upgrade to Pro" answers 409 (already on this plan) and loads the module once', async () => {
    const u = userEvent.setup()
    let denied = true
    route(
      {
        [SUMMARY]: () => (denied ? moduleNotInPlan('reports', 'pro') : ok(summary())),
        'POST /api/platform/subscription': () => problem(409),
      },
      'pro',
    )
    at('/reports')
    renderApp()
    await screen.findByRole('button', { name: 'Upgrade to Pro' })
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2)) // the refresh after the denial
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
    denied = false

    await u.click(screen.getByRole('button', { name: 'Upgrade to Pro' }))

    expect(await screen.findByRole('table', { name: 'Summary by currency' })).toBeInTheDocument()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(2)
    expect(screen.queryByRole('button', { name: 'Upgrade to Pro' })).not.toBeInTheDocument()
  })

  it('applies a denial that comes back after the 409 again, without a loop', async () => {
    const u = userEvent.setup()
    route(
      { [SUMMARY]: () => moduleNotInPlan('reports', 'pro'), 'POST /api/platform/subscription': () => problem(409) },
      'pro',
    )
    at('/reports')
    renderApp()
    await screen.findByRole('button', { name: 'Upgrade to Pro' })
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))

    await u.click(screen.getByRole('button', { name: 'Upgrade to Pro' }))

    await waitFor(() => expect(calls(SUMMARY)).toHaveLength(2))
    await settle()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(2)
    expect(screen.getByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()
  })
})

describe('concurrency 5c: a denial on a plan that lists the module can be retried', () => {
  it('shows "Try again" for a denial without upgradeTo, loads the page once and locks it again on a new 403', async () => {
    const u = userEvent.setup()
    let denied = true
    route({ [SUMMARY]: () => (denied ? moduleNotInPlan('reports', null) : ok(summary())) }, 'pro')
    at('/reports')
    renderApp()
    const retry = await screen.findByRole('button', { name: 'Try again' })
    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)

    // A second 403: locked again, one more request and no loop.
    await u.click(retry)
    await settle()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(2)
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeInTheDocument()

    denied = false
    await u.click(screen.getByRole('button', { name: 'Try again' }))

    expect(await screen.findByRole('table', { name: 'Summary by currency' })).toBeInTheDocument()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(3)
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
  })

  it('does not offer "Try again" when the plan lacks the module', async () => {
    route({}, 'free')
    at('/reports')
    renderApp()

    expect(await screen.findByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
  })
})

describe('concurrency 6: a plan change refetches once', () => {
  it('shows the reports after a Free to Pro upgrade from the page prompt, after one request', async () => {
    const u = userEvent.setup()
    route({ [SUMMARY]: () => ok(summary()), 'POST /api/platform/subscription': () => ok(tenantOn('pro')) }, 'free')
    at('/reports')
    renderApp()
    const upgrade = await screen.findByRole('button', { name: 'Upgrade to Pro' })
    expect(calls(SUMMARY)).toHaveLength(0)

    await u.click(upgrade)

    expect(await screen.findByRole('table', { name: 'Summary by currency' })).toBeInTheDocument()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
    expect(calls('GET /api/platform/tenant')).toHaveLength(1)
  })

  it('shows the dashboard Sales card after an upgrade without a reload', async () => {
    const u = userEvent.setup()
    route(
      {
        'GET /api/platform/crm/customers?limit=1': () => ok(customerList([customerItem(1)], { total: 6 })),
        [STATEMENT]: () => ok(statement()),
        [SUMMARY]: () => ok(summary()),
        'POST /api/platform/subscription': () => ok(tenantOn('pro')),
      },
      'free',
    )
    at('/')
    renderApp(<Upgrader planCode="pro" />)
    await screen.findByText('Sales reports are available on Pro.')
    expect(calls(SUMMARY)).toHaveLength(0)

    await u.click(screen.getByRole('button', { name: 'Change plan' }))

    expect(await screen.findByText('3 orders, revenue $250.00, net $245.00')).toBeInTheDocument()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(1)
    expect(screen.queryByText('Sales reports are available on Pro.')).not.toBeInTheDocument()
  })

  it('refetches an open page once when the plan code changes', async () => {
    const u = userEvent.setup()
    route({ [STATEMENT]: () => ok(statement()), 'POST /api/platform/subscription': () => ok(tenantOn('pro')) }, 'free')
    at('/billing')
    renderApp(<Upgrader planCode="pro" />)
    await screen.findByRole('table', { name: 'Commission entries' })

    await u.click(screen.getByRole('button', { name: 'Change plan' }))
    await waitFor(() => expect(calls(STATEMENT)).toHaveLength(2))
    await settle()

    expect(calls(STATEMENT)).toHaveLength(2)
  })
})

describe('concurrency 7: rapid clicks', () => {
  it('lets the last of several segment clicks win', async () => {
    const u = userEvent.setup()
    const replies = { new: deferred(), repeat: deferred(), vip: deferred() }
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1)])),
      [customersUrl('new', 0)]: () => replies.new.promise,
      [customersUrl('repeat', 0)]: () => replies.repeat.promise,
      [customersUrl('vip', 0)]: () => replies.vip.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer1@example.test' })

    await u.click(within(main()).getByRole('button', { name: 'New' }))
    await u.click(within(main()).getByRole('button', { name: 'Repeat' }))
    await u.click(within(main()).getByRole('button', { name: 'VIP' }))
    await act(async () => replies.vip.resolve(ok(customerList([customerItem(3)]))))
    await act(async () => replies.new.resolve(ok(customerList([customerItem(1000)]))))
    await act(async () => replies.repeat.resolve(ok(customerList([customerItem(2000)]))))

    expect(await screen.findByRole('link', { name: 'customer3@example.test' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'customer1000@example.test' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'customer2000@example.test' })).not.toBeInTheDocument()
    expect(within(main()).getByRole('button', { name: 'VIP' })).toHaveAttribute('aria-pressed', 'true')
  })

  it('keeps the offset inside the pages: Next stops at the end, Previous at 0, and the last click wins', async () => {
    const u = userEvent.setup()
    const slow = deferred()
    const first = Array.from({ length: 25 }, (_, i) => customerItem(i))
    route({
      [CUSTOMERS]: () => ok(customerList(first, { total: 30 })),
      [customersUrl(null, 25)]: () => slow.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('table', { name: 'Customers' })
    const previous = () => within(main()).getByRole('button', { name: 'Previous' })
    const next = () => within(main()).getByRole('button', { name: 'Next' })

    await u.click(next()) // the request for offset 25 runs
    await u.click(next()) // past the end: no second page exists
    expect(next()).toBeDisabled()
    await u.click(previous()) // back to 0 while 25 still runs
    expect(previous()).toBeDisabled()
    await u.click(previous())
    await act(async () => slow.resolve(ok(customerList([customerItem(900)], { total: 30, offset: 25 }))))
    await settle()

    expect(calls(customersUrl(null, 25))).toHaveLength(1)
    expect(fetchMock.mock.calls.map(([input]) => String(input)).filter((u2) => u2.includes('crm/customers'))).toEqual([
      '/api/platform/crm/customers?limit=25&offset=0',
      '/api/platform/crm/customers?limit=25&offset=25',
      '/api/platform/crm/customers?limit=25&offset=0',
    ])
    expect(screen.queryByRole('link', { name: 'customer900@example.test' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'customer0@example.test' })).toBeInTheDocument()
  })

  it('does not enable Next from the total of another segment', async () => {
    const u = userEvent.setup()
    const slow = deferred()
    route({
      [CUSTOMERS]: () => ok(customerList([customerItem(1)], { total: 100 })),
      [customersUrl('vip', 0)]: () => slow.promise,
    })
    at('/crm')
    renderApp()
    await screen.findByRole('link', { name: 'customer1@example.test' })
    expect(within(main()).getByRole('button', { name: 'Next' })).toBeEnabled()

    await u.click(within(main()).getByRole('button', { name: 'VIP' }))

    expect(within(main()).getByRole('button', { name: 'Next' })).toBeDisabled()
    await act(async () => slow.resolve(ok(customerList([customerItem(5)], { total: 1 }))))
  })
})

describe('module page and routes', () => {
  it('keeps Commerce and Website as not built yet', async () => {
    route({}, 'growth')
    at('/website')

    renderApp()

    expect(await screen.findByText("This module's page is not built yet.")).toBeInTheDocument()
  })

  it('does not mount a locked module page and sends no request', async () => {
    route({ [SUMMARY]: () => ok(summary()) }, 'free')
    at('/reports')

    renderApp()

    expect(await screen.findByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()
    expect(screen.queryByLabelText('Period')).not.toBeInTheDocument()
    await settle()
    expect(calls(SUMMARY)).toHaveLength(0)
  })

  it('marks Customers current on the profile route', async () => {
    route({ 'GET /api/platform/crm/customers/cus_1': () => ok(customerProfile()) })
    at('/crm/cus_1')

    renderApp()

    await screen.findByRole('table', { name: 'Orders' })
    expect(within(switcher()).getByRole('link', { name: 'Customers' })).toHaveAttribute('aria-current', 'page')
    expect(within(switcher()).getByRole('link', { name: 'Dashboard' })).not.toHaveAttribute('aria-current')
  })

  it('does not wait on the shown route when it is not found', async () => {
    route()
    at('/billing/x')

    renderApp()

    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
  })
})
