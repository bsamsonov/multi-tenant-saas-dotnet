import { render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from './App.tsx'
import { modules } from './modules.ts'
import { apiFetch } from './api/http.ts'
import { SessionProvider } from './session/SessionProvider.tsx'
import { createSession, RELOGIN_KEY, SESSION_ENDED_MESSAGE, type Session } from './session/session.ts'

const fetchMock = vi.fn<typeof fetch>()

const user = {
  userId: 'u-1',
  userName: 'Alice Baker',
  email: 'alice@example.test',
  tenant: 'bakery-a',
  tenants: ['bakery-a'],
  logoutUrl: '/bff/logout?sid=abc%2B1',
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

function renderApp(session: Session = createSession({ storage: memory(), navigate: vi.fn() })) {
  render(
    <SessionProvider session={session}>
      <App />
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
  it('shows the user, the tenant and a Sign out link to the logout URL from /bff/user', async () => {
    fetchMock.mockResolvedValue(ok(user))

    renderApp()

    const banner = screen.getByRole('banner')
    expect(await within(banner).findByText('Alice Baker')).toBeInTheDocument()
    expect(within(banner).getByText('bakery-a')).toBeInTheDocument()
    expect(within(banner).getByRole('link', { name: 'Sign out' })).toHaveAttribute('href', '/bff/logout?sid=abc%2B1')
    expect(screen.queryByRole('link', { name: 'Sign in' })).not.toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('says so when no tenant is selected', async () => {
    fetchMock.mockResolvedValue(ok({ ...user, tenant: null }))

    renderApp()

    expect(await within(screen.getByRole('banner')).findByText('No tenant selected')).toBeInTheDocument()
  })

  it('falls back to the email when the user has no name', async () => {
    fetchMock.mockResolvedValue(ok({ ...user, userName: null }))

    renderApp()

    expect(await within(screen.getByRole('banner')).findByText('alice@example.test')).toBeInTheDocument()
  })

  it('starts the quiet re-login when a call gets 401', async () => {
    const storage = memory()
    const navigate = vi.fn()
    const session = createSession({ storage, navigate, now: () => 50_000 })
    fetchMock.mockResolvedValueOnce(ok(user))
    renderApp(session)
    await within(screen.getByRole('banner')).findByText('Alice Baker')

    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(navigate).toHaveBeenCalledWith('/bff/login?returnUrl=%2Fcustomers%3Ftab%3Da%23x')
    expect(storage.getItem(RELOGIN_KEY)).toBe('50000')
  })

  it('shows the message and a Sign in link when the loop guard stops a second re-login', async () => {
    const storage = memory()
    const navigate = vi.fn()
    const session = createSession({ storage, navigate, now: () => 50_000 })
    fetchMock.mockResolvedValueOnce(ok(user))
    renderApp(session)
    await within(screen.getByRole('banner')).findByText('Alice Baker')
    // A re-login was attempted a moment ago (the marker is only cleared by a bootstrap).
    storage.setItem(RELOGIN_KEY, '49000')

    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
    expect(await screen.findByRole('alert')).toHaveTextContent(SESSION_ENDED_MESSAGE)
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/bff/login?returnUrl=%2Fcustomers%3Ftab%3Da%23x')
    expect(screen.queryByRole('link', { name: 'Sign out' })).not.toBeInTheDocument()
  })
})

describe('module catalog', () => {
  it('has unique ids', () => {
    const ids = modules.map((m) => m.id)
    expect(new Set(ids).size).toBe(ids.length)
  })
})
