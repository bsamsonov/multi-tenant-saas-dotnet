// The page itself, without the App gate that shows "Loading…" first: it must say nothing and link nothing until the
// tenant is ready (the same rule as the Commerce page).
import { render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { tenantOn } from '../test-harness.tsx'
import { WebsitePage, SITE_NOT_SET_UP_MESSAGE } from './WebsitePage.tsx'

const tenantState = vi.hoisted(() => ({ current: { status: 'loading' } as { status: string } & Record<string, unknown> }))

vi.mock('../tenant/TenantProvider.tsx', () => ({ useTenant: () => ({ state: tenantState.current }) }))
vi.mock('../session/SessionProvider.tsx', () => ({
  useSession: () => ({ status: 'signedIn', user: { isTenantAdmin: true } }),
}))

describe('WebsitePage', () => {
  beforeEach(() => {
    tenantState.current = { status: 'loading' }
  })

  it.each([
    ['loading', { status: 'loading' }],
    ['failed', { status: 'error', message: 'Could not load.' }],
    ['without a tenant', { status: 'noTenant' }],
  ])('shows no message and no links while the tenant is %s', (_name, state) => {
    tenantState.current = state

    render(<WebsitePage />)

    expect(screen.queryByText(SITE_NOT_SET_UP_MESSAGE)).not.toBeInTheDocument()
    expect(screen.queryAllByRole('link')).toHaveLength(0)
  })

  it('says the site is not set up only when the tenant is ready and has no website', () => {
    tenantState.current = { status: 'ready', tenant: { ...tenantOn('growth', 'bakery-a'), website: null } }

    render(<WebsitePage />)

    expect(screen.getByText(SITE_NOT_SET_UP_MESSAGE)).toBeInTheDocument()
  })
})
