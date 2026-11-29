// Shared helpers of the page tests: a routed fetch mock, tenant fixtures, payload builders and a render of the whole app.
import { render } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, beforeEach, vi } from 'vitest'
import App from './App.tsx'
import { SessionProvider } from './session/SessionProvider.tsx'
import { createSession, type Session } from './session/session.ts'
import { TenantProvider } from './tenant/TenantProvider.tsx'

export const fetchMock = vi.fn<typeof fetch>()

export const user = {
  userId: 'u-1',
  userName: 'Alice Baker',
  email: 'alice@example.test',
  tenant: 'bakery-a',
  tenants: ['bakery-a'],
  logoutUrl: '/bff/logout?sid=abc',
}

export function ok(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
}

export function problem(status: number, body: unknown = { title: 'x' }) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/problem+json' } })
}

export const moduleNotInPlan = (module: string, upgradeTo: string | null = 'pro') =>
  problem(403, {
    type: 'https://onebiz.dev/problems/module-not-in-plan',
    title: 'Module not in plan',
    status: 403,
    module,
    currentPlan: 'free',
    upgradeTo,
    upgradeUrl: '/billing',
  })

export function memory() {
  const data = new Map<string, string>()
  return {
    getItem: (k: string) => data.get(k) ?? null,
    setItem: (k: string, v: string) => void data.set(k, v),
    removeItem: (k: string) => void data.delete(k),
  }
}

const planItem = (code: string, name: string, sortOrder: number, mods: string[]) => ({
  code,
  name,
  monthlyPrice: sortOrder,
  transactionFeePercent: 1,
  maxUsers: 5,
  modules: mods,
  sortOrder,
})

export const plans = [
  planItem('free', 'Free', 10, ['crm', 'commerce']),
  planItem('growth', 'Growth', 20, ['crm', 'commerce', 'inventory', 'website']),
  planItem('pro', 'Pro', 30, ['crm', 'commerce', 'inventory', 'website', 'integrations', 'reports']),
]

export const tenantOn = (code: string, slug = 'bakery-a') => {
  const p = plans.find((x) => x.code === code)!
  return {
    slug,
    name: slug === 'bakery-a' ? 'Bakery A' : 'Bakery B',
    releaseChannel: 'stable',
    plan: { code: p.code, name: p.name, since: '2026-01-01T00:00:00Z', modules: p.modules },
    commerce: null,
    website: p.modules.includes('website')
      ? { url: `https://${slug}.dev.localhost:7010/`, adminUrl: `https://${slug}.dev.localhost:7010/admin` }
      : null,
  }
}

export type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

/** Routes fetch by "METHOD path"; the session, the plans and a Pro tenant are the defaults. */
export function route(overrides: Record<string, Handler> = {}, plan = 'pro') {
  const handlers: Record<string, Handler> = {
    'GET /bff/user': () => ok(user),
    'GET /api/platform/tenant': () => ok(tenantOn(plan)),
    'GET /api/platform/plans': () => ok(plans),
    ...overrides,
  }
  fetchMock.mockImplementation(async (input, init) => {
    const handler = handlers[`${init?.method ?? 'GET'} ${String(input)}`]
    if (!handler) {
      throw new Error(`Unexpected request: ${init?.method ?? 'GET'} ${String(input)}`)
    }
    return handler(init)
  })
}

export const calls = (key: string) =>
  fetchMock.mock.calls.filter(([input, init]) => `${init?.method ?? 'GET'} ${String(input)}` === key)

export function deferred() {
  let resolve!: (r: Response) => void
  const promise = new Promise<Response>((r) => (resolve = r))
  return { promise, resolve }
}

/** A reply that rejects with an AbortError when the request is aborted (like fetch) and resolves on demand. */
export function abortable(init: RequestInit | undefined) {
  let resolve!: (r: Response) => void
  const promise = new Promise<Response>((res, rej) => {
    resolve = res
    init?.signal?.addEventListener('abort', () => rej(new DOMException('The operation was aborted.', 'AbortError')))
  })
  return { promise, resolve, signal: init?.signal }
}

export function renderApp(extra?: ReactNode, session: Session = createSession({ storage: memory(), navigate: vi.fn() })) {
  return render(
    <SessionProvider session={session}>
      <TenantProvider>
        <App />
        {extra}
      </TenantProvider>
    </SessionProvider>,
  )
}

export function useFetchMock() {
  beforeEach(() => {
    vi.stubGlobal('fetch', fetchMock)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    fetchMock.mockReset()
    window.history.replaceState(null, '', '/')
  })
}

// Payload builders (the wire shape: camelCase, kebab-case enums, decimals as numbers).

export const customerItem = (n: number, over: Record<string, unknown> = {}) => ({
  customerId: `cus_${n}`,
  email: `customer${n}@example.test`,
  hasAccount: true,
  createdAt: '2026-01-05T10:00:00+00:00',
  orderCount: 2,
  lastOrderAt: '2026-11-20T09:30:00+00:00',
  lifetimeValue: [{ currencyCode: 'usd', amount: 120.5 }],
  segment: 'repeat',
  ...over,
})

export const customerList = (items: unknown[], over: Record<string, unknown> = {}) => ({
  segments: { new: 3, repeat: 2, vip: 1 },
  total: items.length,
  limit: 25,
  offset: 0,
  customers: items,
  ...over,
})

export const customerProfile = (over: Record<string, unknown> = {}) => ({
  customerId: 'cus_1',
  email: 'customer1@example.test',
  hasAccount: true,
  createdAt: '2026-01-05T10:00:00+00:00',
  orderCount: 2,
  lastOrderAt: '2026-11-20T09:30:00+00:00',
  firstOrderAt: '2026-02-01T08:00:00+00:00',
  lifetimeValue: [{ currencyCode: 'usd', amount: 120.5 }],
  segment: 'repeat',
  orders: [
    {
      orderId: 'order_1',
      displayId: 1001,
      placedAt: '2026-02-01T08:00:00+00:00',
      currencyCode: 'usd',
      total: 50,
      paymentStatus: 'captured',
      capturedAmount: 50,
      capturedAt: '2026-02-01T08:05:00+00:00',
    },
    {
      orderId: 'order_2',
      displayId: 1002,
      placedAt: '2026-11-20T09:30:00+00:00',
      currencyCode: 'usd',
      total: 70.5,
      paymentStatus: 'awaiting',
      capturedAmount: null,
      capturedAt: null,
    },
  ],
  ...over,
})

export const statement = (over: Record<string, unknown> = {}) => ({
  period: '2026-11',
  subscription: { planCode: 'pro', monthlyPrice: 30 },
  commissions: [{ currencyCode: 'usd', capturedTotal: 200, commissionTotal: 4, entries: 2 }],
  entries: [
    {
      paymentId: 'pay_1',
      orderId: 'order_1',
      currencyCode: 'usd',
      capturedAmount: 150,
      planCode: 'pro',
      ratePercent: 2,
      commissionAmount: 3,
      capturedAt: '2026-11-03T12:00:00+00:00',
    },
    {
      paymentId: 'pay_2',
      orderId: 'order_2',
      currencyCode: 'usd',
      capturedAmount: 50,
      planCode: 'pro',
      ratePercent: 2,
      commissionAmount: 1,
      capturedAt: '2026-11-05T12:00:00+00:00',
    },
  ],
  ...over,
})

export const summary = (over: Record<string, unknown> = {}) => ({
  period: '2026-11',
  generatedAt: '2026-11-29T10:00:00+00:00',
  currencies: [{ currency: 'usd', ordersPlaced: 3, orderValue: 300, revenue: 250, commission: 5, netRevenue: 245 }],
  daily: [{ date: '2026-11-03', currency: 'usd', ordersPlaced: 2, revenue: 150 }],
  topCustomers: [{ customerId: 'cus_1', email: 'customer1@example.test', currency: 'usd', revenue: 200, orders: 2 }],
  ...over,
})
