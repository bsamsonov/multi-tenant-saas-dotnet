// Step 6.5: the owner email's deep link, /open/{slug}/orders/{orderId}, through the whole app.
import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { createSession } from './session/session.ts'
import { calls, deferred, memory, ok, problem, renderApp, route, tenantOn, useFetchMock, user, type Handler } from './test-harness.tsx'

useFetchMock()

const OPEN = '/open/bakery-b/orders/order_1'
const TARGET = '/apps/commerce/app/orders/order_1?onebiz-tenant=bakery-b'
const noContent = () => new Response(null, { status: 204 })
const at = (path: string) => window.history.replaceState(null, '', path)
const banner = () => screen.getByRole('banner')

function newSession() {
  const navigate = vi.fn()
  const replace = vi.fn()
  return { navigate, replace, session: createSession({ storage: memory(), navigate, replace }) }
}

/** /bff/user for a user of several tenants: the nth answer selects `selected[n]` (the last one repeats). */
function sessionOf(selected: (string | null)[], tenants = ['bakery-a', 'bakery-b']): Handler {
  let n = 0
  return () => ok({ ...user, tenants, tenant: selected[Math.min(n++, selected.length - 1)] })
}

const tenantByHeader: Handler = (init) => ok(tenantOn('pro', new Headers(init?.headers).get('X-OneBiz-Tenant') ?? 'bakery-a'))

describe('the deep link route', () => {
  it('opens the order at once, replacing this page in the history, when the session already works in its tenant', async () => {
    const { navigate, replace, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-b']), 'GET /api/platform/tenant': tenantByHeader })
    at(OPEN)

    renderApp(undefined, session)

    expect(await screen.findByText('Opening order order_1 in bakery-b…')).toBeInTheDocument()
    await waitFor(() => expect(replace).toHaveBeenCalledWith(TARGET))
    expect(replace).toHaveBeenCalledTimes(1)
    // Not a navigation that adds an entry: Back from the admin must not land on /open/... and open the admin again.
    expect(navigate).not.toHaveBeenCalled()
    expect(calls('POST /bff/tenant')).toHaveLength(0)
  })

  it('asks before switching: no request and no navigation without the click', async () => {
    const { navigate, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-a']), 'GET /api/platform/tenant': tenantByHeader })
    at(OPEN)

    renderApp(undefined, session)

    expect(await screen.findByText('This order belongs to bakery-b. You are working in bakery-a.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Switch to bakery-b and open the order' })).toBeEnabled()
    expect(screen.getByRole('link', { name: 'Stay in bakery-a' })).toHaveAttribute('href', '/')
    await act(async () => undefined)
    expect(calls('POST /bff/tenant')).toHaveLength(0)
    expect(navigate).not.toHaveBeenCalled()
  })

  it('switches on the click and navigates once the reload shows the order tenant', async () => {
    const u = userEvent.setup()
    const { navigate, replace, session } = newSession()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    at(OPEN)
    renderApp(undefined, session)

    await u.click(await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' }))

    await waitFor(() => expect(navigate).toHaveBeenCalledWith(TARGET))
    expect(navigate).toHaveBeenCalledTimes(1)
    expect(replace).not.toHaveBeenCalled()
    expect(JSON.parse(String(calls('POST /bff/tenant')[0]![1]!.body))).toEqual({ tenant: 'bakery-b' })
    expect(calls('GET /bff/user')).toHaveLength(2)
  })

  it('does not navigate when the reloaded tenant is not the order tenant', async () => {
    const u = userEvent.setup()
    const { navigate, session } = newSession()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-c'], ['bakery-a', 'bakery-b', 'bakery-c']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': noContent,
    })
    at(OPEN)
    renderApp(undefined, session)

    await u.click(await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' }))

    expect(await screen.findByText('The tenant changed in another tab.')).toBeInTheDocument()
    expect(navigate).not.toHaveBeenCalled()
  })

  it('disables the button while the switch is pending and sends one request', async () => {
    const u = userEvent.setup()
    const reply = deferred()
    const { navigate, session } = newSession()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => reply.promise,
    })
    at(OPEN)
    renderApp(undefined, session)
    const button = await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' })

    await u.click(button)
    await u.click(button)

    expect(button).toBeDisabled()
    expect(within(banner()).getByLabelText('Tenant')).toBeDisabled()
    expect(calls('POST /bff/tenant')).toHaveLength(1)
    await act(async () => reply.resolve(noContent()))
    await waitFor(() => expect(navigate).toHaveBeenCalledTimes(1))
  })

  it('does not navigate when the user left the page while the switch was pending', async () => {
    const u = userEvent.setup()
    const reply = deferred()
    const { navigate, session } = newSession()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-b']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => reply.promise,
    })
    at(OPEN)
    renderApp(undefined, session)
    await u.click(await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' }))

    await u.click(screen.getByRole('link', { name: 'Stay in bakery-a' }))
    expect(window.location.pathname).toBe('/')
    await act(async () => reply.resolve(noContent()))
    await waitFor(() => expect(calls('GET /bff/user')).toHaveLength(2))
    await act(async () => undefined)

    expect(navigate).not.toHaveBeenCalled()
    expect(window.location.pathname).toBe('/')
  })

  it('is disabled while the switcher of the top bar switches', async () => {
    const u = userEvent.setup()
    const reply = deferred()
    route({
      'GET /bff/user': sessionOf(['bakery-a', 'bakery-c'], ['bakery-a', 'bakery-b', 'bakery-c']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => reply.promise,
    })
    at(OPEN)
    renderApp()
    const button = await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' })

    await u.selectOptions(within(banner()).getByLabelText('Tenant'), 'bakery-c')

    expect(button).toBeDisabled()
    await act(async () => reply.resolve(noContent()))
  })

  it('says "not a member" on 403 and "could not switch" on another error, without navigating', async () => {
    const u = userEvent.setup()
    const { navigate, session } = newSession()
    let status = 403
    route({
      'GET /bff/user': sessionOf(['bakery-a']),
      'GET /api/platform/tenant': tenantByHeader,
      'POST /bff/tenant': () => (status === 403 ? problem(403) : new Response(null, { status })),
    })
    at(OPEN)
    renderApp(undefined, session)
    const button = await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' })

    await u.click(button)
    expect(await screen.findByText('You are not a member of bakery-b.')).toBeInTheDocument()
    status = 500
    await u.click(button)

    expect(await screen.findByText('Could not switch the tenant.')).toBeInTheDocument()
    expect(screen.queryByText('You are not a member of bakery-b.')).not.toBeInTheDocument()
    expect(navigate).not.toHaveBeenCalled()
  })

  it('offers a new sign-in, and no switch, for a tenant the user does not belong to', async () => {
    const { navigate, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-a']), 'GET /api/platform/tenant': tenantByHeader })
    at('/open/bakery-z/orders/order_1')

    renderApp(undefined, session)

    expect(await screen.findByText('You do not have access to bakery-z.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Sign in again' })).toHaveAttribute(
      'href',
      `/bff/login?returnUrl=${encodeURIComponent('/open/bakery-z/orders/order_1')}`,
    )
    expect(screen.getByRole('link', { name: 'Back to the dashboard' })).toHaveAttribute('href', '/')
    expect(calls('POST /bff/tenant')).toHaveLength(0)
    expect(navigate).not.toHaveBeenCalled()
  })

  it('works without a selected tenant, before the "select a tenant" screen', async () => {
    const u = userEvent.setup()
    const { navigate, session } = newSession()
    route({
      'GET /bff/user': sessionOf([null, 'bakery-b']),
      'GET /api/platform/tenant': () => problem(400),
      'POST /bff/tenant': noContent,
    })
    at(OPEN)
    renderApp(undefined, session)

    expect(await screen.findByText('This order belongs to bakery-b. No tenant is selected.')).toBeInTheDocument()
    expect(screen.queryByText('Select a tenant to continue.')).not.toBeInTheDocument()
    await u.click(screen.getByRole('button', { name: 'Switch to bakery-b and open the order' }))

    await waitFor(() => expect(navigate).toHaveBeenCalledWith(TARGET))
  })

  it('works while the tenant data failed to load', async () => {
    route({
      'GET /bff/user': sessionOf(['bakery-a']),
      'GET /api/platform/tenant': () => new Response(null, { status: 500 }),
    })
    at(OPEN)

    renderApp()

    expect(await screen.findByRole('button', { name: 'Switch to bakery-b and open the order' })).toBeInTheDocument()
    expect(screen.queryByText('Could not load your workspace data.')).not.toBeInTheDocument()
  })

  it('returns an anonymous visitor through the sign-in link to this path', async () => {
    route({ 'GET /bff/user': () => new Response(null, { status: 401 }) })
    at(`${OPEN}?utm=mail`)

    renderApp()

    expect(await screen.findByRole('link', { name: 'Sign in' })).toHaveAttribute(
      'href',
      `/bff/login?returnUrl=${encodeURIComponent(`${OPEN}?utm=mail`)}`,
    )
  })

  it.each([
    '/open/Bad_Slug/orders/x',
    '/open/ab/orders/order_1',
    '/open/bakery-b/orders/order%20one',
    '/open/bakery-b/orders/%E0%A4%A',
    '/open/bakery-b',
    '/open/bakery-b/orders',
    '/open/bakery-b/invoices/order_1',
    '/open/bakery-b/orders/order_1/extra',
  ])('shows "Page not found" for %s', async (path) => {
    const { navigate, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-a']), 'GET /api/platform/tenant': tenantByHeader })
    at(path)

    renderApp(undefined, session)

    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
    expect(navigate).not.toHaveBeenCalled()
    expect(calls('POST /bff/tenant')).toHaveLength(0)
  })

  it('builds the target from the validated segments only, never from the query', async () => {
    const { navigate, replace, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-b']), 'GET /api/platform/tenant': tenantByHeader })
    at(`${OPEN}?next=https://evil.example&returnUrl=/x#frag`)

    renderApp(undefined, session)

    await waitFor(() => expect(replace).toHaveBeenCalledWith(TARGET))
    expect(navigate).not.toHaveBeenCalled()
  })

  it('names the order tenant in the target, so a switch in another tab before the document request ends in a 409', async () => {
    const { replace, session } = newSession()
    route({ 'GET /bff/user': sessionOf(['bakery-b']), 'GET /api/platform/tenant': tenantByHeader })
    at('/open/bakery-b/orders/order_1')

    renderApp(undefined, session)

    await waitFor(() => expect(replace).toHaveBeenCalledTimes(1))
    const url = new URL(String(replace.mock.calls[0]![0]), 'https://localhost')
    expect(url.pathname).toBe('/apps/commerce/app/orders/order_1')
    expect(url.searchParams.getAll('onebiz-tenant')).toEqual(['bakery-b'])
  })
})
