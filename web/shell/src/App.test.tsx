import { act, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import type { ReactNode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from './App.tsx'
import { modules } from './modules.ts'
import { apiFetch, ModuleNotInPlanError } from './api/http.ts'
import { SessionProvider, useSessionApi } from './session/SessionProvider.tsx'
import { TenantProvider, useTenant } from './tenant/TenantProvider.tsx'
import { SITE_NOT_SET_UP_MESSAGE } from './pages/WebsitePage.tsx'
import { createSession, RELOGIN_KEY, SESSION_ENDED_MESSAGE, type Session } from './session/session.ts'

const fetchMock = vi.fn<typeof fetch>()

const user = {
  userId: 'u-1',
  userName: 'Alice Baker',
  email: 'alice@example.test',
  tenant: 'bakery-a',
  tenants: ['bakery-a'],
  logoutUrl: '/bff/logout?sid=abc%2B1',
  isTenantAdmin: false,
}

function ok(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
}

function memory() {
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

// Deliberately unsorted.
const plans = [
  planItem('pro', 'Pro', 30, ['crm', 'commerce', 'inventory', 'website', 'integrations', 'reports']),
  planItem('free', 'Free', 10, ['crm', 'commerce']),
  planItem('growth', 'Growth', 20, ['crm', 'commerce', 'inventory', 'website']),
]

const tenantOn = (code: string) => {
  const p = plans.find((x) => x.code === code)!
  return {
    slug: 'bakery-a',
    name: 'Bakery A',
    releaseChannel: 'stable',
    plan: { code: p.code, name: p.name, since: '2026-01-01T00:00:00Z', modules: p.modules },
    commerce: null,
    website: null,
  }
}

function problem(status: number, body: unknown = { title: 'x' }) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/problem+json' } })
}

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

/** Routes fetch by "METHOD path"; /bff/user, plans and a Free tenant are the defaults. */
function route(overrides: Record<string, Handler> = {}) {
  const handlers: Record<string, Handler> = {
    'GET /bff/user': () => ok(user),
    'GET /api/platform/tenant': () => ok(tenantOn('free')),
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

const calls = (key: string) =>
  fetchMock.mock.calls.filter(([input, init]) => `${init?.method ?? 'GET'} ${String(input)}` === key)

function deferred() {
  let resolve!: (r: Response) => void
  const promise = new Promise<Response>((r) => (resolve = r))
  return { promise, resolve }
}

function renderApp(session: Session = createSession({ storage: memory(), navigate: vi.fn() }), extra?: ReactNode) {
  render(
    <SessionProvider session={session}>
      <TenantProvider>
        <App />
        {extra}
      </TenantProvider>
    </SessionProvider>,
  )
  return session
}

beforeEach(() => {
  vi.stubGlobal('fetch', fetchMock)
  window.history.replaceState(null, '', '/customers?tab=a#x')
})

afterEach(() => {
  vi.unstubAllGlobals()
  fetchMock.mockReset()
  window.history.replaceState(null, '', '/')
})

describe('App while loading', () => {
  it('shows a status text, the product name and the module list', () => {
    fetchMock.mockReturnValue(new Promise(() => undefined))

    renderApp()

    expect(screen.getByRole('status')).toHaveTextContent(/loading/i)
    expect(within(screen.getByRole('banner')).getByText('OneBiz')).toBeInTheDocument()
    const items = within(screen.getByRole('navigation')).getAllByRole('listitem')
    expect(items.map((i) => i.textContent)).toEqual(modules.map((m) => m.title))
    expect(screen.getByRole('main')).toBeInTheDocument()
  })
})

describe('App when anonymous', () => {
  it('offers a Sign in link back to the current location and does not redirect by itself', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    const navigate = vi.fn()

    renderApp(createSession({ storage: memory(), navigate }))

    const link = await screen.findByRole('link', { name: 'Sign in' })
    expect(link).toHaveAttribute('href', '/bff/login?returnUrl=%2Fcustomers%3Ftab%3Da%23x')
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Sign out' })).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(navigate).not.toHaveBeenCalled()
  })
})

describe('App when signed in', () => {
  it('shows the user, the tenant with its plan badge and a Sign out link to the logout URL from /bff/user', async () => {
    route()

    renderApp()

    const banner = screen.getByRole('banner')
    expect(await within(banner).findByText('Alice Baker')).toBeInTheDocument()
    expect(await within(banner).findByText('Bakery A')).toBeInTheDocument()
    expect(within(banner).getByText('Free')).toBeInTheDocument()
    expect(within(banner).getByRole('link', { name: 'Sign out' })).toHaveAttribute('href', '/bff/logout?sid=abc%2B1')
    expect(screen.queryByRole('link', { name: 'Sign in' })).not.toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('says so when no tenant is selected and does not load tenant data', async () => {
    route({ 'GET /bff/user': () => ok({ ...user, tenant: null }) })

    renderApp()

    expect(await within(screen.getByRole('banner')).findByText('No tenant selected')).toBeInTheDocument()
    expect(await screen.findByText('Select a tenant to continue.')).toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(0)
    expect(calls('GET /api/platform/plans')).toHaveLength(0)
  })

  it('falls back to the email when the user has no name', async () => {
    route({ 'GET /bff/user': () => ok({ ...user, userName: null }) })

    renderApp()

    expect(await within(screen.getByRole('banner')).findByText('alice@example.test')).toBeInTheDocument()
  })

  it('starts the quiet re-login when a call gets 401', async () => {
    const storage = memory()
    const navigate = vi.fn()
    const session = createSession({ storage, navigate, now: () => 50_000 })
    route()
    renderApp(session)
    await within(screen.getByRole('banner')).findByText('Alice Baker')

    fetchMock.mockReset()
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(navigate).toHaveBeenCalledWith('/bff/login?returnUrl=%2Fcustomers%3Ftab%3Da%23x')
    expect(storage.getItem(RELOGIN_KEY)).toBe('50000')
  })

  it('shows the message and a Sign in link when the loop guard stops a second re-login', async () => {
    const storage = memory()
    const navigate = vi.fn()
    const session = createSession({ storage, navigate, now: () => 50_000 })
    route()
    renderApp(session)
    await within(screen.getByRole('banner')).findByText('Alice Baker')
    // A re-login was attempted a moment ago (the marker is only cleared by a bootstrap).
    storage.setItem(RELOGIN_KEY, '49000')

    fetchMock.mockReset()
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
    expect(await screen.findByRole('alert')).toHaveTextContent(SESSION_ENDED_MESSAGE)
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/bff/login?returnUrl=%2Fcustomers%3Ftab%3Da%23x')
    expect(screen.queryByRole('link', { name: 'Sign out' })).not.toBeInTheDocument()
  })
})

const switcher = () => screen.getByRole('navigation', { name: 'Modules' })

describe('app switcher and badges', () => {
  it('shows no badges while the tenant data loads, then the plan badges of a Free tenant', async () => {
    const tenantReply = deferred()
    route({ 'GET /api/platform/tenant': () => tenantReply.promise })
    window.history.replaceState(null, '', '/crm')

    renderApp()

    await within(screen.getByRole('banner')).findByText('Alice Baker')
    expect(within(switcher()).getAllByRole('link')).toHaveLength(modules.length)
    expect(within(switcher()).queryByRole('img')).not.toBeInTheDocument()
    expect(within(switcher()).queryByText('Growth')).not.toBeInTheDocument()

    await act(async () => tenantReply.resolve(ok(tenantOn('free'))))

    expect(await within(switcher()).findByLabelText('Available on Growth')).toHaveTextContent('Growth')
    expect(within(switcher()).getByLabelText('Available on Pro')).toHaveTextContent('Pro')
    expect(within(switcher()).getAllByRole('img')).toHaveLength(2)
    const customers = within(switcher()).getByRole('link', { name: 'Customers' })
    expect(customers).toHaveAttribute('aria-current', 'page')
    expect(within(switcher()).getByRole('link', { name: /Website/ })).not.toHaveAttribute('aria-current')
  })

  it('labels a locked module without any plan to offer as not available', async () => {
    route({
      'GET /api/platform/plans': () => ok(plans.filter((p) => p.code === 'free')),
    })

    renderApp()

    expect(await within(switcher()).findAllByLabelText('Not available on your plan')).toHaveLength(2)
    expect(switcher().querySelectorAll('.plan-badge')).toHaveLength(0)
  })

  it('navigates inside the shell without a page load and marks the active module', async () => {
    route()
    const u = userEvent.setup()
    window.history.replaceState(null, '', '/')
    renderApp()
    await within(switcher()).findByLabelText('Available on Growth')

    await u.click(within(switcher()).getByRole('link', { name: 'Commerce' }))

    expect(window.location.pathname).toBe('/commerce')
    expect(screen.getByRole('heading', { name: 'Commerce' })).toBeInTheDocument()
    expect(within(switcher()).getByRole('link', { name: 'Commerce' })).toHaveAttribute('aria-current', 'page')
    expect(calls('GET /bff/user')).toHaveLength(1)
  })

  it('treats a trailing slash as the same page', async () => {
    route()
    window.history.replaceState(null, '', '/crm/')

    renderApp()

    expect(await screen.findByRole('heading', { name: 'Customers' })).toBeInTheDocument()
    expect(within(switcher()).getByRole('link', { name: 'Customers' })).toHaveAttribute('aria-current', 'page')
  })

  it('says Page not found for an unknown path', async () => {
    route()
    window.history.replaceState(null, '', '/nope')

    renderApp()

    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
    expect(within(switcher()).queryByRole('link', { current: 'page' })).not.toBeInTheDocument()
  })
})

describe('tenant data states', () => {
  it('shows a retry for a failed load and loads again on Try again', async () => {
    let fail = true
    route({
      'GET /api/platform/plans': () => (fail ? problem(500) : ok(plans)),
    })
    const u = userEvent.setup()

    renderApp()

    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load your workspace data.')
    expect(within(switcher()).queryByRole('img')).not.toBeInTheDocument()
    fail = false
    await u.click(screen.getByRole('button', { name: 'Try again' }))

    expect(await within(switcher()).findByLabelText('Available on Growth')).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('shows a payload of the wrong shape as an error', async () => {
    route({ 'GET /api/platform/plans': () => ok({ not: 'a list' }) })

    renderApp()

    expect(await screen.findByRole('alert')).toBeInTheDocument()
  })

  it('treats a 400 (no tenant selected) as noTenant', async () => {
    route({ 'GET /api/platform/tenant': () => problem(400) })

    renderApp()

    expect(await screen.findByText('Select a tenant to continue.')).toBeInTheDocument()
  })

  it('leaves a 401 to the session layer: no error is shown', async () => {
    const navigate = vi.fn()
    route({ 'GET /api/platform/tenant': () => new Response(null, { status: 401 }) })

    renderApp(createSession({ storage: memory(), navigate }))

    await waitFor(() => expect(navigate).toHaveBeenCalled())
    expect(screen.queryByText('Could not load your workspace data.')).not.toBeInTheDocument()
  })
})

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

function ReloadSession() {
  const session = useSessionApi()
  return (
    <button type="button" onClick={() => void session.reload()}>
      Reload session
    </button>
  )
}

describe('module page', () => {
  it('shows the page of an open module', async () => {
    route()
    window.history.replaceState(null, '', '/commerce')

    renderApp()

    expect(await screen.findByRole('heading', { name: 'Commerce' })).toBeInTheDocument()
    expect(screen.getByText('Only a tenant admin can open the store admin.')).toBeInTheDocument()
  })

  async function openWebsite(overrides: Record<string, Handler> = {}) {
    route(overrides)
    window.history.replaceState(null, '', '/website')
    const u = userEvent.setup()
    renderApp(
      undefined,
      <>
        <DenyCrm />
        <ReloadSession />
      </>,
    )
    const button = await screen.findByRole('button', { name: 'Upgrade to Growth' })
    return { u, button }
  }

  it('shows the upgrade prompt for a locked module', async () => {
    await openWebsite()

    expect(screen.getByText(/Website is available on the Growth plan\. Your tenant is on Free\./)).toBeInTheDocument()
  })

  it('upgrades on 200 and opens the module at once without reloading', async () => {
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => ok(tenantOn('growth')) })

    await u.click(button)

    expect(await screen.findByText(SITE_NOT_SET_UP_MESSAGE)).toBeInTheDocument()
    expect(JSON.parse(String(calls('POST /api/platform/subscription')[0]![1]!.body))).toEqual({ planCode: 'growth' })
    expect(within(banner()).getByText('Growth')).toBeInTheDocument()
    expect(within(switcher()).queryByLabelText('Available on Growth')).not.toBeInTheDocument()
    expect(within(switcher()).getByLabelText('Available on Pro')).toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(1)
    expect(calls('GET /bff/user')).toHaveLength(1)
  })

  it('disables the button while the request runs', async () => {
    const reply = deferred()
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => reply.promise })

    await u.click(button)

    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeDisabled()
    await act(async () => reply.resolve(ok(tenantOn('growth'))))
    await screen.findByText(SITE_NOT_SET_UP_MESSAGE)
  })

  it('re-enables the button after a failure', async () => {
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => problem(403) })

    await u.click(button)

    expect(await screen.findByText('Only a tenant admin can change the plan.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeEnabled()
  })

  it.each([
    [429, 'Too many plan changes. Try again in a minute.'],
    [500, 'Could not change the plan. Try again.'],
  ])('shows the message for %i', async (status, text) => {
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => problem(status) })

    await u.click(button)

    expect(await screen.findByText(text)).toBeInTheDocument()
  })

  it('refreshes the tenant on 409', async () => {
    let upgraded = false
    const { u, button } = await openWebsite({
      'POST /api/platform/subscription': () => {
        upgraded = true
        return problem(409)
      },
      'GET /api/platform/tenant': () => ok(tenantOn(upgraded ? 'growth' : 'free')),
    })

    await u.click(button)

    expect(await screen.findByText(SITE_NOT_SET_UP_MESSAGE)).toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(2)
  })

  it('shows a message when the reload after a 409 fails, and keeps the button disabled during the reload', async () => {
    let conflict = false
    const reload = deferred()
    const { u, button } = await openWebsite({
      'POST /api/platform/subscription': () => {
        conflict = true
        return problem(409)
      },
      'GET /api/platform/tenant': () => (conflict ? reload.promise : ok(tenantOn('free'))),
    })

    await u.click(button)

    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeDisabled()
    await act(async () => reload.resolve(problem(500)))
    expect(await screen.findByText('Could not reload your plan. Try again.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeEnabled()
  })

  it('does not start a second plan change from another route while one is pending', async () => {
    const reply = deferred()
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => reply.promise })
    await u.click(button)

    await u.click(within(switcher()).getByRole('link', { name: /Reports/ }))

    const proButton = screen.getByRole('button', { name: 'Upgrade to Pro' })
    expect(proButton).toBeDisabled()
    await u.click(proButton)
    expect(calls('POST /api/platform/subscription')).toHaveLength(1)

    await act(async () => reply.resolve(ok(tenantOn('growth'))))
    await u.click(within(switcher()).getByRole('link', { name: /Website/ }))
    expect(await screen.findByText(SITE_NOT_SET_UP_MESSAGE)).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Website' })).toBeInTheDocument()
  })

  it('does not store a plan change answer for another tenant: it asks the session instead', async () => {
    const reload = deferred()
    let switched = false
    const { u, button } = await openWebsite({
      'GET /bff/user': () => ok(switched ? { ...user, tenant: 'bakery-b', tenants: ['bakery-a', 'bakery-b'] } : user),
      'POST /api/platform/subscription': () => {
        switched = true
        return ok({ ...tenantOn('growth'), slug: 'bakery-b', name: 'Bakery B' })
      },
      'GET /api/platform/tenant': () => (switched ? reload.promise : ok(tenantOn('free'))),
    })

    await u.click(button)

    expect(await screen.findByRole('status')).toHaveTextContent(/loading/i)
    expect(screen.queryByText('Bakery B')).not.toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(2)
    await act(async () => reload.resolve(ok({ ...tenantOn('pro'), slug: 'bakery-b', name: 'Bakery B' })))
    expect(await within(banner()).findByText('Bakery B')).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('does not store a plan change answer once the session has moved to another tenant', async () => {
    const reply = deferred()
    let moved = false
    const bakeryB = (code: string) => ({ ...tenantOn(code), slug: 'bakery-b', name: 'Bakery B' })
    const { u, button } = await openWebsite({
      'POST /api/platform/subscription': () => reply.promise,
      'GET /bff/user': () => ok(moved ? { ...user, tenant: 'bakery-b', tenants: ['bakery-a', 'bakery-b'] } : user),
      'GET /api/platform/tenant': (init) =>
        ok(new Headers(init?.headers).get('X-OneBiz-Tenant') === 'bakery-b' ? bakeryB('pro') : tenantOn('free')),
    })
    await u.click(button) // the change is made for bakery-a
    moved = true
    await u.click(screen.getByRole('button', { name: 'Reload session' }))
    await within(banner()).findByText('Bakery B')

    await act(async () => reply.resolve(ok(tenantOn('growth'))))

    // The answer belongs to bakery-a: dropped, nothing else is asked, bakery-b keeps its own plan.
    expect(within(banner()).getByText('Bakery B')).toBeInTheDocument()
    expect(within(banner()).getByText('Pro')).toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(2)
  })

  it('does not report a superseded reload after a 409 as a failure', async () => {
    let conflict = false
    let reloads = 0
    const first = deferred()
    const second = deferred()
    const { u, button } = await openWebsite({
      'POST /api/platform/subscription': () => {
        conflict = true
        return problem(409)
      },
      'GET /api/platform/tenant': () => {
        if (!conflict) {
          return ok(tenantOn('free'))
        }

        return ++reloads === 1 ? first.promise : second.promise
      },
    })

    await u.click(button) // 409: the conflict reload is pending
    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeDisabled()
    await u.click(screen.getByRole('button', { name: 'Deny' })) // starts a newer refresh
    expect(calls('GET /api/platform/tenant')).toHaveLength(3)

    await act(async () => first.resolve(ok(tenantOn('free'))))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Upgrade to Growth' })).toBeDisabled()

    await act(async () => second.resolve(ok(tenantOn('growth'))))
    expect(await screen.findByText(SITE_NOT_SET_UP_MESSAGE)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('does not carry a page message over to another module page', async () => {
    const { u, button } = await openWebsite({ 'POST /api/platform/subscription': () => problem(403) })
    await u.click(button)
    expect(await screen.findByText('Only a tenant admin can change the plan.')).toBeInTheDocument()

    await u.click(within(switcher()).getByRole('link', { name: /Reports/ }))

    expect(screen.getByRole('heading', { name: 'Reports' })).toBeInTheDocument()
    expect(screen.queryByText('Only a tenant admin can change the plan.')).not.toBeInTheDocument()
  })

  it('shows text only when no plan offers the module', async () => {
    route({ 'GET /api/platform/plans': () => ok(plans.filter((p) => p.code === 'free')) })
    window.history.replaceState(null, '', '/website')

    renderApp()

    expect(await screen.findByText('Website is not available on your plan.')).toBeInTheDocument()
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })
})

const banner = () => screen.getByRole('banner')

describe('applyDenial', () => {
  function Denier({ upgradeTo }: { upgradeTo: string | null }) {
    const { applyDenial } = useTenant()
    return (
      <button
        type="button"
        onClick={() =>
          applyDenial(
            new ModuleNotInPlanError(
              { type: 'https://onebiz.dev/problems/module-not-in-plan' },
              { module: 'crm', currentPlan: 'free', upgradeTo, upgradeUrl: '/billing' },
            ),
          )
        }
      >
        Deny
      </button>
    )
  }

  it('locks an open module with the server upgradeTo and refreshes the tenant in the background', async () => {
    const u = userEvent.setup()
    route()
    renderApp(undefined, <Denier upgradeTo="pro" />)
    await within(switcher()).findByLabelText('Available on Growth')
    const proBefore = within(switcher()).getAllByLabelText('Available on Pro').length

    const refresh = deferred()
    route({ 'GET /api/platform/tenant': () => refresh.promise })
    await u.click(screen.getByRole('button', { name: 'Deny' }))

    // The server's value (pro) wins over the computed one (crm is open on Free).
    expect(within(switcher()).getAllByLabelText('Available on Pro')).toHaveLength(proBefore + 1)
    expect(within(switcher()).getByLabelText('Available on Growth')).toBeInTheDocument()
    expect(calls('GET /api/platform/tenant')).toHaveLength(2) // the first load and the background refresh

    await act(async () => refresh.resolve(ok(tenantOn('free'))))
    // The same tenant on the same plan: the background refresh keeps the denial (no reopen-and-retry loop).
    expect(await within(switcher()).findAllByLabelText('Available on Pro')).toHaveLength(proBefore + 1)
    expect(calls('GET /api/platform/tenant')).toHaveLength(2)
  })

  it('labels a denial without upgradeTo as not available', async () => {
    const u = userEvent.setup()
    route()
    renderApp(undefined, <Denier upgradeTo={null} />)
    await within(switcher()).findByLabelText('Available on Growth')

    const refresh = deferred()
    route({ 'GET /api/platform/tenant': () => refresh.promise })
    await u.click(screen.getByRole('button', { name: 'Deny' }))

    expect(within(switcher()).getByLabelText('Not available on your plan')).toBeInTheDocument()
    await act(async () => refresh.resolve(ok(tenantOn('free'))))
  })
})

describe('applyDenial in one batch', () => {
  function DoubleDenier() {
    const { applyDenial } = useTenant()
    const deny = (module: string, upgradeTo: string) =>
      applyDenial(
        new ModuleNotInPlanError(
          { type: 'https://onebiz.dev/problems/module-not-in-plan' },
          { module, currentPlan: 'pro', upgradeTo, upgradeUrl: '/billing' },
        ),
      )
    return (
      <button
        type="button"
        onClick={() => {
          deny('website', 'growth')
          deny('reports', 'pro')
        }}
      >
        Deny both
      </button>
    )
  }

  it('keeps both denials when they are applied before a render', async () => {
    const u = userEvent.setup()
    route({ 'GET /api/platform/tenant': () => ok(tenantOn('pro')) })
    renderApp(undefined, <DoubleDenier />)
    await within(banner()).findByText('Pro')
    expect(within(switcher()).queryAllByRole('img')).toHaveLength(0)

    route({ 'GET /api/platform/tenant': () => problem(500) })
    await u.click(screen.getByRole('button', { name: 'Deny both' }))

    expect(within(switcher()).getByLabelText('Available on Growth')).toBeInTheDocument()
    expect(within(switcher()).getByLabelText('Available on Pro')).toBeInTheDocument()
  })
})

describe('module catalog', () => {
  it('has unique ids', () => {
    const ids = modules.map((m) => m.id)
    expect(new Set(ids).size).toBe(ids.length)
  })
})
