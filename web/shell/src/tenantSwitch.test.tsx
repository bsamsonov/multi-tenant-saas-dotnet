// Step 6.5: the tenant switcher, the 409 tenant precondition and the owner-email deep link, through the whole app.
import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { ModuleNotInPlanError } from './api/http.ts'
import { useSessionApi } from './session/SessionProvider.tsx'
import { createSession, tenantSwitchedNotice } from './session/session.ts'
import { useTenant, type ChangePlanResult } from './tenant/TenantProvider.tsx'
import {
  calls,
  customerItem,
  customerList,
  deferred,
  memory,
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
} from './test-harness.tsx'

useFetchMock()

const CUSTOMERS = 'GET /api/platform/crm/customers?limit=25&offset=0'
const PROFILE = 'GET /api/platform/crm/customers/cus_1'
const noContent = () => new Response(null, { status: 204 })
const mismatch = (expected = 'bakery-a', current: string | null = 'bakery-b') =>
  problem(409, {
    type: 'https://onebiz.dev/problems/tenant-mismatch',
    title: 'The selected tenant has changed',
    status: 409,
    expectedTenant: expected,
    currentTenant: current,
  })

const at = (path: string) => window.history.replaceState(null, '', path)
const headerOf = (init: RequestInit | undefined) => new Headers(init?.headers).get('X-OneBiz-Tenant')
const callHeader = (key: string, index = 0) => headerOf(calls(key)[index]![1])
const banner = () => screen.getByRole('banner')
const tenantSelect = () => screen.getByLabelText('Tenant')
const settle = () => act(async () => undefined)

/** /bff/user for a user of several tenants: the nth answer selects `selected[n]` (the last one repeats). */
function sessionOf(selected: (string | null)[], tenants = ['bakery-a', 'bakery-b']): Handler {
  let n = 0
  return () => ok({ ...user, tenants, tenant: selected[Math.min(n++, selected.length - 1)] })
}

/** The tenant endpoint answers for the tenant the request names, the way the gateway's precondition guarantees. */
const tenantByHeader: Handler = (init) => ok(tenantOn('pro', headerOf(init) ?? 'bakery-a'))

function newSession() {
  const navigate = vi.fn()
  return { navigate, session: createSession({ storage: memory(), navigate }) }
}

function PlanChanger({ onResult }: { onResult: (result: ChangePlanResult) => void }) {
  const { changePlan } = useTenant()
  return (
    <button type="button" onClick={() => void changePlan('growth').then(onResult)}>
      Change plan
    </button>
  )
}

function SessionReloader({ onReload }: { onReload?: (loaded: Promise<boolean>) => void }) {
  const session = useSessionApi()
  return (
    <button type="button" onClick={() => onReload?.(session.reload())}>
      Reload session
    </button>
  )
}

function DenyCrm() {
  const { applyDenial } = useTenant()
  return (
    <button
      type="button"
      onClick={() =>
        applyDenial(
          new ModuleNotInPlanError(
            { type: 'https://onebiz.dev/problems/module-not-in-plan' },
            { module: 'crm', currentPlan: 'free', upgradeTo: 'pro', upgradeUrl: '/billing' },
          ),
        )
      }
    >
      Deny
    </button>
  )
}

describe('the X-OneBiz-Tenant header', () => {
  it('goes on every platform call for the slug shown, except the tenant-independent plan catalog', async () => {
    route({ 'GET /bff/user': sessionOf(['bakery-a']), 'GET /api/platform/tenant': tenantByHeader, [CUSTOMERS]: () => ok(customerList([])) })
    at('/crm')

    renderApp()

    await screen.findByText(/No customers/i)
    expect(callHeader('GET /api/platform/tenant')).toBe('bakery-a')
    expect(callHeader(CUSTOMERS)).toBe('bakery-a')
    expect(callHeader('GET /api/platform/plans')).toBeNull()
    expect(callHeader('GET /bff/user')).toBeNull()
  })
})

describe('the tenant switcher', () => {
  it('is not shown for a user of one tenant', async () => {
    route({ 'GET /api/platform/tenant': tenantByHeader })

    renderApp()

    await within(banner()).findByText('Bakery A')
    expect(screen.queryByLabelText('Tenant')).not.toBeInTheDocument()
  })

  it('lists the slugs of the user and selects the current one', async () => {
    route({ 'GET /bff/user': sessionOf(['bakery-b']), 'GET /api/platform/tenant': tenantByHeader })

    renderApp()

    const select = await screen.findByLabelText('Tenant')
    expect(within(select).getAllByRole('option').map((o) => o.textContent)).toEqual(['bakery-a', 'bakery-b'])
    expect(select).toHaveValue('bakery-b')
  })

  it('switches: posts the tenant, asks /bff/user again and shows the tenant that came back', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')

    expect(await within(banner()).findByText('Bakery B')).toBeInTheDocument()
    expect(tenantSelect()).toHaveValue('bakery-b')
    const post = calls('POST /bff/tenant')
    expect(post).toHaveLength(1)
    expect(JSON.parse(String(post[0]![1]!.body))).toEqual({ tenant: 'bakery-b' })
    expect(new Headers(post[0]![1]!.headers).get('X-CSRF')).toBe('1')
    expect(calls('GET /bff/user')).toHaveLength(2)
    expect(calls('GET /api/platform/tenant').map(([, init]) => headerOf(init))).toEqual(['bakery-a', 'bakery-b'])
  })

  it('shows what the reload returned, not what was asked for (another tab switched again)', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-c'], ['bakery-a', 'bakery-b', 'bakery-c']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')

    await waitFor(() => expect(tenantSelect()).toHaveValue('bakery-c'))
  })

  it('stays disabled while the switch is pending and sends one request', async () => {
    const u = userEvent.setup()
    const reply = deferred()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => reply.promise,
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')
    expect(tenantSelect()).toBeDisabled()
    await u.selectOptions(tenantSelect(), 'bakery-a').catch(() => undefined)
    await act(async () => reply.resolve(noContent()))

    await waitFor(() => expect(tenantSelect()).toBeEnabled())
    expect(calls('POST /bff/tenant')).toHaveLength(1)
  })

  it('says "not a member" on 403 and keeps the selection', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => problem(403),
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')

    expect(await screen.findByText('You are not a member of bakery-b.')).toBeInTheDocument()
    expect(tenantSelect()).toHaveValue('bakery-a')
    expect(tenantSelect()).toBeEnabled()
    expect(calls('GET /bff/user')).toHaveLength(1)
  })

  it('says it could not switch on any other error', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => new Response(null, { status: 500 }),
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')

    expect(await screen.findByText('Could not switch the tenant.')).toBeInTheDocument()
    expect(tenantSelect()).toHaveValue('bakery-a')
  })

  it('says it could not switch when the switch worked but the session could not be reloaded', async () => {
    const u = userEvent.setup()
    let users = 0
    route({
      'GET /bff/user': () => (++users === 1 ? ok({ ...user, tenants: ['bakery-a', 'bakery-b'] }) : new Response(null, { status: 500 })),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    renderApp()
    await within(banner()).findByText('Bakery A')

    await u.selectOptions(tenantSelect(), 'bakery-b')

    expect(await screen.findByText('Could not switch the tenant.')).toBeInTheDocument()
    expect(tenantSelect()).toHaveValue('bakery-a') // the signed-in state is kept
  })

  it('is disabled while a plan change runs, and a plan change cannot start while a switch is pending', async () => {
    const u = userEvent.setup()
    const planReply = deferred()
    const switchReply = deferred()
    const results: ChangePlanResult[] = []
    route(
      {
        'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
        'GET /api/platform/tenant': tenantByHeader,
        'POST /api/platform/subscription': () => planReply.promise,
        'POST /bff/tenant': () => switchReply.promise,
      },
      'free',
    )
    renderApp(<PlanChanger onResult={(r) => results.push(r)} />)
    await within(banner()).findByText('Bakery A')

    await u.click(screen.getByRole('button', { name: 'Change plan' }))
    expect(tenantSelect()).toBeDisabled()
    await act(async () => planReply.resolve(ok(tenantOn('growth'))))
    await waitFor(() => expect(tenantSelect()).toBeEnabled())

    await u.selectOptions(tenantSelect(), 'bakery-b')
    await u.click(screen.getByRole('button', { name: 'Change plan' }))

    expect(results.at(-1)).toEqual({ status: 'busy' })
    expect(calls('POST /api/platform/subscription')).toHaveLength(1)
    await act(async () => switchReply.resolve(noContent()))
  })

  it('goes from a customer profile to the customers list, and keeps other routes', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b', 'bakery-a']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
      [PROFILE]: () => ok({ customerId: 'cus_1' }),
      [CUSTOMERS]: () => ok(customerList([])),
      'GET /api/platform/reports/summary': () => ok(summary()),
    })
    at('/crm/cus_1')
    renderApp()
    await waitFor(() => expect(calls(PROFILE)).toHaveLength(1))

    await u.selectOptions(tenantSelect(), 'bakery-b')

    await waitFor(() => expect(window.location.pathname).toBe('/crm'))
    expect(calls(PROFILE)).toHaveLength(1) // the old tenant's customer id is never asked of the new tenant
    await screen.findByText(/No customers/i)

    at('/reports')
    window.dispatchEvent(new PopStateEvent('popstate'))
    await u.selectOptions(tenantSelect(), 'bakery-a')
    await waitFor(() => expect(calls('GET /bff/user')).toHaveLength(3))
    expect(window.location.pathname).toBe('/reports')
  })

  it('drops the old tenant data and its denials: the new tenant starts clean', async () => {
    const u = userEvent.setup()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
      [CUSTOMERS]: () => ok(customerList([])),
    })
    at('/crm')
    renderApp(<DenyCrm />)
    await screen.findByText(/No customers/i)
    await u.click(screen.getByRole('button', { name: 'Deny' }))
    expect(await screen.findByRole('button', { name: 'Upgrade to Pro' })).toBeInTheDocument()

    await u.selectOptions(tenantSelect(), 'bakery-b')

    expect(await screen.findByText(/No customers/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Upgrade to Pro' })).not.toBeInTheDocument()
    expect(callHeader(CUSTOMERS, 1)).toBe('bakery-b')
  })

  it('the reload that started after the 204 wins over an older reload that resolves later', async () => {
    const u = userEvent.setup()
    const older = deferred()
    const newer = deferred()
    let users = 0
    route({
      'GET /bff/user': () => {
        const n = ++users
        if (n === 1) return ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: 'bakery-a' })
        return n === 2 ? older.promise : newer.promise
      },
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    const { session } = newSession()
    const reloads: Promise<boolean>[] = []
    renderApp(<SessionReloader onReload={(p) => reloads.push(p)} />, session)
    await within(banner()).findByText('Bakery A')
    await u.click(screen.getByRole('button', { name: 'Reload session' })) // request 2, still pending
    await u.selectOptions(tenantSelect(), 'bakery-b') // 204, then request 3

    await act(async () => newer.resolve(ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: 'bakery-b' })))
    await act(async () => older.resolve(ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: 'bakery-a' })))
    await settle()

    expect(tenantSelect()).toHaveValue('bakery-b')
    expect(await within(banner()).findByText('Bakery B')).toBeInTheDocument()
    expect(await reloads[0]).toBe(true)
  })
})

describe('a tenant-mismatch 409', () => {
  const CARDS = {
    customers: 'GET /api/platform/crm/customers?limit=1',
    statement: 'GET /api/platform/billing/statement',
    summary: 'GET /api/platform/reports/summary',
  }

  /**
   * A gateway whose session tenant is `server.tenant`: calls made for another tenant get the 409. Another tab switches to
   * bakery-b right after this tab loaded its tenant data, so the three dashboard cards for bakery-a are refused.
   */
  function routeGateway(extra: Record<string, Handler> = {}) {
    const server = { tenant: 'bakery-a', switchAfterTenantLoad: true }
    const guard = (init: RequestInit | undefined, answer: () => Response) =>
      headerOf(init) === server.tenant ? answer() : mismatch(headerOf(init) ?? '', server.tenant)
    route({
      'GET /bff/user': () => ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: server.tenant }),
      'GET /api/platform/tenant': (init) => {
        const answer = ok(tenantOn('pro', headerOf(init) ?? 'bakery-a'))
        if (server.switchAfterTenantLoad) {
          server.switchAfterTenantLoad = false
          server.tenant = 'bakery-b'
        }

        return answer
      },
      [CARDS.customers]: (init) => guard(init, () => ok(customerList([]))),
      [CARDS.statement]: (init) => guard(init, () => ok(statement())),
      [CARDS.summary]: (init) => guard(init, () => ok(summary())),
      'POST /bff/tenant': (init) => {
        server.tenant = (JSON.parse(String(init?.body)) as { tenant: string }).tenant
        return noContent()
      },
      ...extra,
    })
  }

  it('reloads the session once for many simultaneous answers, shows one notice and does not retry', async () => {
    routeGateway()

    renderApp()

    expect(await within(banner()).findByText('Bakery B')).toBeInTheDocument()
    expect(screen.getAllByText(tenantSwitchedNotice('bakery-b'))).toHaveLength(1)
    expect(calls('GET /bff/user')).toHaveLength(2) // the start and one reload for three refusals
    for (const key of Object.values(CARDS)) {
      expect(calls(key).map(([, init]) => headerOf(init))).toEqual(['bakery-a', 'bakery-b']) // refused once, then the new tenant's page
    }
  })

  it('removes the notice with its Dismiss button', async () => {
    const u = userEvent.setup()
    routeGateway()
    renderApp()
    expect(await screen.findByText(tenantSwitchedNotice('bakery-b'))).toBeInTheDocument()

    await u.click(screen.getByRole('button', { name: 'Dismiss' }))

    expect(screen.queryByText(tenantSwitchedNotice('bakery-b'))).not.toBeInTheDocument()
  })

  it('removes the notice when the user switches the tenant themselves', async () => {
    const u = userEvent.setup()
    routeGateway()
    renderApp()
    expect(await screen.findByText(tenantSwitchedNotice('bakery-b'))).toBeInTheDocument()

    await u.selectOptions(tenantSelect(), 'bakery-a')

    await waitFor(() => expect(tenantSelect()).toHaveValue('bakery-a'))
    expect(screen.queryByText(/switched in another tab/)).not.toBeInTheDocument()
  })

  it('shows no notice when the reload finds the tenant unchanged', async () => {
    let userCalls = 0
    route({
      'GET /bff/user': () => (++userCalls, ok({ ...user, tenants: ['bakery-a', 'bakery-b'], tenant: 'bakery-a' })),
      'GET /api/platform/tenant': tenantByHeader,
      [CARDS.customers]: () => mismatch('bakery-b', 'bakery-a'),
      [CARDS.statement]: () => ok(statement()),
      [CARDS.summary]: () => ok(summary()),
    })

    renderApp()

    await waitFor(() => expect(userCalls).toBe(2))
    await settle()
    expect(screen.queryByText(/switched in another tab/)).not.toBeInTheDocument()
    expect(within(banner()).getByText('Bakery A')).toBeInTheDocument()
  })

  it('refuses a plan change: nothing changes locally, nothing is retried, the session reload shows the new tenant', async () => {
    const u = userEvent.setup()
    const results: ChangePlanResult[] = []
    route(
      {
        'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
        'GET /api/platform/tenant': tenantByHeader,
        'POST /api/platform/subscription': () => mismatch('bakery-a', 'bakery-b'),
      },
      'free',
    )
    renderApp(<PlanChanger onResult={(r) => results.push(r)} />)
    await within(banner()).findByText('Bakery A')

    await u.click(screen.getByRole('button', { name: 'Change plan' }))

    await waitFor(() => expect(results).toEqual([{ status: 'tenantChanged' }]))
    expect(calls('POST /api/platform/subscription')).toHaveLength(1)
    expect(callHeader('POST /api/platform/subscription')).toBe('bakery-a')
    expect(await within(banner()).findByText('Bakery B')).toBeInTheDocument() // the session reload, not the refusal, moved the shell
    expect(screen.queryByText('Could not change the plan. Try again.')).not.toBeInTheDocument()
  })
})

describe('an answer started for a tenant is never stored for another one', () => {
  it('drops a late tenant answer after A, B, A', async () => {
    const u = userEvent.setup()
    const lateA = deferred()
    let tenantCalls = 0
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b', 'bakery-a']),
      'GET /api/platform/tenant': (init) =>
        ++tenantCalls === 1 ? lateA.promise : ok(tenantOn(tenantCalls === 3 ? 'pro' : 'free', headerOf(init) ?? 'bakery-a')),
      'POST /bff/tenant': noContent,
    })
    renderApp()
    await waitFor(() => expect(tenantCalls).toBe(1))

    await u.selectOptions(tenantSelect(), 'bakery-b')
    await within(banner()).findByText('Bakery B')
    await u.selectOptions(tenantSelect(), 'bakery-a')
    expect(await within(banner()).findByText('Pro')).toBeInTheDocument()

    await act(async () => lateA.resolve(ok(tenantOn('free', 'bakery-a'))))
    await settle()

    expect(within(banner()).getByText('Pro')).toBeInTheDocument()
    expect(within(banner()).queryByText('Free')).not.toBeInTheDocument()
  })

  it('drops a late page answer after A, B, A', async () => {
    const u = userEvent.setup()
    const lateA = deferred()
    let customerCalls = 0
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b', 'bakery-a']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
      [CUSTOMERS]: () =>
        ++customerCalls === 1 ? lateA.promise : ok(customerList([customerItem(customerCalls, { email: `c${customerCalls}@example.test` })])),
    })
    at('/crm')
    renderApp()
    await waitFor(() => expect(customerCalls).toBe(1))

    await u.selectOptions(tenantSelect(), 'bakery-b')
    await waitFor(() => expect(customerCalls).toBe(2))
    await u.selectOptions(tenantSelect(), 'bakery-a')
    await waitFor(() => expect(customerCalls).toBe(3))
    await act(async () => lateA.resolve(ok(customerList([customerItem(99, { email: 'old@example.test' })]))))
    await settle()

    expect(screen.queryByText('old@example.test')).not.toBeInTheDocument()
  })
})
