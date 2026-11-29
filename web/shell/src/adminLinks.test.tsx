// Step 6.6: the entries to the store admin (Commerce page) and to the site and its admin (Website page).
import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'
import { useSessionApi } from './session/SessionProvider.tsx'
import { calls, deferred, ok, renderApp, route, tenantOn, useFetchMock, user, type Handler } from './test-harness.tsx'

useFetchMock()

const at = (path: string) => window.history.replaceState(null, '', path)
const main = () => screen.getByRole('main')
const admin = { ...user, isTenantAdmin: true }

function ReloadSession() {
  const session = useSessionApi()
  return (
    <button type="button" onClick={() => void session.reload()}>
      Reload session
    </button>
  )
}

/** The tenant payload for the slug the request was made for (the header), like the platform does. */
const tenantByHeader =
  (plan = 'pro', mutate: (tenant: ReturnType<typeof tenantOn>) => unknown = (t) => t): Handler =>
  (init) =>
    ok(mutate(tenantOn(plan, new Headers(init?.headers).get('X-OneBiz-Tenant') ?? 'bakery-a')))

describe('Commerce page', () => {
  it('links a tenant admin to the store admin, its orders and its products, in new tabs, for the shown tenant', async () => {
    route({ 'GET /bff/user': () => ok(admin) })
    at('/commerce')

    renderApp()

    const open = await screen.findByRole('link', { name: 'Open the store admin' })
    expect(open).toHaveAttribute('href', '/apps/commerce/app/?onebiz-tenant=bakery-a')
    expect(screen.getByRole('link', { name: 'Orders' })).toHaveAttribute('href', '/apps/commerce/app/orders?onebiz-tenant=bakery-a')
    expect(screen.getByRole('link', { name: 'Products' })).toHaveAttribute('href', '/apps/commerce/app/products?onebiz-tenant=bakery-a')
    for (const link of within(main()).getAllByRole('link')) {
      expect(link).toHaveAttribute('target', '_blank')
      expect(link).toHaveAttribute('rel', 'noopener noreferrer')
    }
  })

  it('shows no link to anybody who is not a tenant admin, and says why', async () => {
    route()
    at('/commerce')

    renderApp()

    expect(await screen.findByText('Only a tenant admin can open the store admin.')).toBeInTheDocument()
    expect(within(main()).queryAllByRole('link')).toHaveLength(0)
  })

  it('treats a user payload without isTenantAdmin as a non-admin', async () => {
    const withoutFlag: Record<string, unknown> = { ...admin }
    delete withoutFlag.isTenantAdmin
    route({ 'GET /bff/user': () => ok(withoutFlag) })
    at('/commerce')

    renderApp()

    expect(await screen.findByText('Only a tenant admin can open the store admin.')).toBeInTheDocument()
    expect(within(main()).queryAllByRole('link')).toHaveLength(0)
  })

  it('shows the links of the new tenant only after its data arrived, and none of the old one meanwhile', async () => {
    const u = userEvent.setup()
    let n = 0
    const reply = deferred()
    route({
      'GET /bff/user': () => ok({ ...admin, tenants: ['bakery-a', 'bakery-b'], tenant: n++ === 0 ? 'bakery-a' : 'bakery-b' }),
      'GET /api/platform/tenant': (init) =>
        new Headers(init?.headers).get('X-OneBiz-Tenant') === 'bakery-b' ? reply.promise : ok(tenantOn('pro', 'bakery-a')),
    })
    at('/commerce')
    renderApp(<ReloadSession />)
    await screen.findByRole('link', { name: 'Open the store admin' })

    await u.click(screen.getByRole('button', { name: 'Reload session' }))

    await waitFor(() => expect(calls('GET /api/platform/tenant')).toHaveLength(2))
    expect(screen.queryByRole('link', { name: 'Open the store admin' })).not.toBeInTheDocument()
    await act(async () => reply.resolve(ok(tenantOn('pro', 'bakery-b'))))
    expect(await screen.findByRole('link', { name: 'Open the store admin' })).toHaveAttribute(
      'href',
      '/apps/commerce/app/?onebiz-tenant=bakery-b',
    )
    for (const link of within(main()).getAllByRole('link')) {
      expect(link.getAttribute('href')).toMatch(/\?onebiz-tenant=bakery-b$/)
    }
  })

  it('shows the upgrade prompt, not the links, when the plan lacks the module', async () => {
    route(
      {
        'GET /bff/user': () => ok(admin),
        'GET /api/platform/tenant': tenantByHeader('free', (t) => ({ ...t, plan: { ...t.plan!, modules: ['crm'] } })),
      },
      'free',
    )
    at('/commerce')

    renderApp()

    expect(await screen.findByText(/Commerce is available on the/)).toBeInTheDocument()
    expect(within(main()).queryAllByRole('link')).toHaveLength(0)
  })
})

describe('Website page', () => {
  it('links everybody to the site and a tenant admin to the site admin, in new tabs, with the URLs of the platform', async () => {
    route({ 'GET /bff/user': () => ok(admin) }, 'growth')
    at('/website')

    renderApp()

    const site = await screen.findByRole('link', { name: 'Open the site' })
    expect(site).toHaveAttribute('href', 'https://bakery-a.dev.localhost:7010/')
    expect(screen.getByRole('link', { name: 'Open the site admin' })).toHaveAttribute(
      'href',
      'https://bakery-a.dev.localhost:7010/admin',
    )
    for (const link of within(main()).getAllByRole('link')) {
      expect(link).toHaveAttribute('target', '_blank')
      expect(link).toHaveAttribute('rel', 'noopener noreferrer')
    }
  })

  it('shows a non-admin the site link and why there is no admin link', async () => {
    route({}, 'growth')
    at('/website')

    renderApp()

    expect(await screen.findByRole('link', { name: 'Open the site' })).toBeInTheDocument()
    expect(screen.getByText('Only a tenant admin can open the site admin.')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Open the site admin' })).not.toBeInTheDocument()
  })

  it.each([
    ['null', null],
    ['missing', undefined],
    ['not an object', 'https://bakery-a.dev.localhost:7010/'],
    ['a plain http site', { url: 'http://bakery-a.dev.localhost:7010/', adminUrl: 'http://bakery-a.dev.localhost:7010/admin' }],
    ['a relative admin url', { url: 'https://bakery-a.dev.localhost:7010/', adminUrl: '/admin' }],
    ['a script url', { url: 'https://bakery-a.dev.localhost:7010/', adminUrl: 'javascript:alert(1)' }],
    ['credentials in the url', { url: 'https://u:p@bakery-a.dev.localhost:7010/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['only the site url', { url: 'https://bakery-a.dev.localhost:7010/' }],
  ])('says the site is not set up yet when website is %s', async (_name, website) => {
    route(
      { 'GET /bff/user': () => ok(admin), 'GET /api/platform/tenant': tenantByHeader('growth', (t) => ({ ...t, website })) },
      'growth',
    )
    at('/website')

    renderApp()

    expect(await screen.findByText('The site is not set up yet.')).toBeInTheDocument()
    expect(within(main()).queryAllByRole('link')).toHaveLength(0)
  })
})
