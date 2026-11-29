import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  createSession,
  loginUrl,
  parseBffUser,
  RELOGIN_KEY,
  RELOGIN_WINDOW_MS,
  SESSION_ENDED_MESSAGE,
  SESSION_FAILED_MESSAGE,
  type Session,
} from './session.ts'
import { apiFetch, SessionExpiredError } from '../api/http.ts'

const fetchMock = vi.fn<typeof fetch>()

const user = {
  userId: 'u-1',
  userName: 'alice',
  email: 'alice@example.test',
  tenant: 'bakery-a',
  tenants: ['bakery-a', 'bakery-b'],
  logoutUrl: '/bff/logout?sid=abc',
}

const memory = () => {
  const data = new Map<string, string>()
  return {
    getItem: (k: string) => data.get(k) ?? null,
    setItem: (k: string, v: string) => void data.set(k, v),
    removeItem: (k: string) => void data.delete(k),
  }
}

function ok(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
}

const unauthorized = () => new Response(null, { status: 401 })

// The 401 listeners in http.ts are module-level: every session a test starts is stopped after it.
const stops: Array<() => void> = []

function startSession(session: Session) {
  const stop = session.start()
  stops.push(stop)
  return stop
}

beforeEach(() => {
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => {
  for (const stop of stops.splice(0)) {
    stop()
  }

  vi.unstubAllGlobals()
  fetchMock.mockReset()
})

describe('loginUrl', () => {
  it('encodes path, query and hash into returnUrl', () => {
    expect(loginUrl({ pathname: '/customers/42', search: '?tab=a&b=c', hash: '#notes' })).toBe(
      '/bff/login?returnUrl=%2Fcustomers%2F42%3Ftab%3Da%26b%3Dc%23notes',
    )
  })

  it('stays local even for a path that looks like a host', () => {
    expect(loginUrl({ pathname: '//evil.example/x', search: '', hash: '' })).toBe(
      '/bff/login?returnUrl=%2F%2Fevil.example%2Fx',
    )
  })
})

describe('parseBffUser', () => {
  it('accepts the contract and normalizes missing optionals to null', () => {
    expect(parseBffUser({ userId: 'u', tenants: [], logoutUrl: '/bff/logout?sid=1' })).toEqual({
      userId: 'u',
      userName: null,
      email: null,
      tenant: null,
      tenants: [],
      logoutUrl: '/bff/logout?sid=1',
    })
  })

  it.each([
    null,
    'text',
    { ...user, userId: 1 },
    { ...user, tenants: 'bakery-a' },
    { ...user, tenants: [1] },
    { ...user, logoutUrl: undefined },
    { ...user, tenant: 5 },
  ])('rejects %j', (value) => {
    expect(() => parseBffUser(value)).toThrow(/payload/)
  })
})

describe('bootstrap', () => {
  it('becomes signedIn with the user from /bff/user and leaves the re-login marker alone', async () => {
    const storage = memory()
    storage.setItem(RELOGIN_KEY, '1000')
    fetchMock.mockResolvedValue(ok(user))
    const session = createSession({ storage })

    expect(session.getState()).toEqual({ status: 'loading' })
    await session.bootstrap()

    expect(session.getState()).toEqual({ status: 'signedIn', user })
    expect(fetchMock.mock.calls[0]?.[0]).toBe('/bff/user')
    expect(storage.getItem(RELOGIN_KEY)).toBe('1000')
  })

  it('becomes anonymous without a message on 401 and does not navigate', async () => {
    const navigate = vi.fn()
    fetchMock.mockResolvedValue(unauthorized())
    const session = createSession({ storage: memory(), navigate })
    startSession(session)

    await session.bootstrap()

    expect(session.getState()).toEqual({ status: 'anonymous' })
    expect(navigate).not.toHaveBeenCalled()
  })

  it('becomes anonymous with a retry message when the payload is malformed or the call fails', async () => {
    fetchMock.mockResolvedValueOnce(ok({ nope: true }))
    const malformed = createSession({ storage: memory() })
    await malformed.bootstrap()
    expect(malformed.getState()).toEqual({ status: 'anonymous', message: SESSION_FAILED_MESSAGE })

    fetchMock.mockResolvedValueOnce(new Response('x', { status: 500 }))
    const failed = createSession({ storage: memory() })
    await failed.bootstrap()
    expect(failed.getState()).toEqual({ status: 'anonymous', message: SESSION_FAILED_MESSAGE })
  })

  it('shares one request between concurrent calls', async () => {
    fetchMock.mockResolvedValue(ok(user))
    const session = createSession({ storage: memory() })

    await Promise.all([session.bootstrap(), session.bootstrap()])

    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('notifies subscribers', async () => {
    fetchMock.mockResolvedValue(ok(user))
    const session = createSession({ storage: memory() })
    const listener = vi.fn()
    session.subscribe(listener)

    await session.bootstrap()

    expect(listener).toHaveBeenCalledTimes(1)
  })
})

describe('quiet re-login', () => {
  const location = { pathname: '/customers/42', search: '?tab=a', hash: '#x' }
  const expectedUrl = '/bff/login?returnUrl=%2Fcustomers%2F42%3Ftab%3Da%23x'

  // `marker` is the time of an earlier re-login attempt; `storage` may already hold one.
  async function signedIn(options: { now?: () => number; storage?: ReturnType<typeof memory>; marker?: number } = {}) {
    const navigate = vi.fn<(url: string) => void>()
    const storage = options.storage ?? memory()
    if (options.marker !== undefined) {
      storage.setItem(RELOGIN_KEY, String(options.marker))
    }

    fetchMock.mockResolvedValueOnce(ok(user))
    const session: Session = createSession({ navigate, storage, now: options.now ?? (() => 100_000), getLocation: () => location })
    const stop = startSession(session)
    await session.bootstrap()

    return { session, navigate, storage, stop }
  }

  it('navigates once to the login with the encoded return URL when a call gets 401 while signed in', async () => {
    const { session, navigate, storage } = await signedIn()
    fetchMock.mockResolvedValue(unauthorized())

    await expect(apiFetch('/api/platform/me')).rejects.toBeInstanceOf(SessionExpiredError)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(navigate).toHaveBeenCalledWith(expectedUrl)
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    expect(session.getState().status).toBe('signedIn')
  })

  it('does not navigate again for further 401s of calls already in flight', async () => {
    const { navigate } = await signedIn()
    fetchMock.mockResolvedValue(unauthorized())

    await Promise.allSettled([apiFetch('/api/a'), apiFetch('/api/b'), apiFetch('/api/c')])

    expect(navigate).toHaveBeenCalledTimes(1)
  })

  it('stops after a second 401 within 30 seconds and shows the message instead of looping', async () => {
    const marker = 100_000 - (RELOGIN_WINDOW_MS - 1)
    const { session, navigate, storage } = await signedIn({ marker })
    fetchMock.mockResolvedValue(unauthorized())

    await expect(apiFetch('/api/platform/me')).rejects.toBeInstanceOf(SessionExpiredError)

    expect(navigate).not.toHaveBeenCalled()
    expect(session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
    expect(storage.getItem(RELOGIN_KEY)).toBe(String(marker))
  })

  it('tries again once the previous attempt is 30 seconds old', async () => {
    const { navigate, storage } = await signedIn({ marker: 100_000 - RELOGIN_WINDOW_MS })
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
  })

  it('does not loop when the platform keeps answering 401 after a successful bootstrap', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    // The return from the login: a new page, the same sessionStorage, /bff/user succeeds, the API still refuses the token.
    first.stop()
    time += 5_000
    const second = await signedIn({ storage, now: () => time })
    // The bootstrap of the returned page must not clear the marker, or the guard has nothing to compare with.
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(second.navigate).not.toHaveBeenCalled()
    expect(second.session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
  })

  it('navigates again after the return when the previous attempt is older than 30 seconds', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    first.stop()
    time += RELOGIN_WINDOW_MS + 1
    const second = await signedIn({ storage, now: () => time })
    // Bootstrap left the first timestamp in place; only the age decides.
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(second.navigate).toHaveBeenCalledTimes(1)
    expect(storage.getItem(RELOGIN_KEY)).toBe(String(time))
  })

  it('treats a marker from the future (clock set back) as stale', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    first.stop()
    time -= 60 * 60 * 1000
    const second = await signedIn({ storage, now: () => time })
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me').catch(() => undefined)

    expect(second.navigate).toHaveBeenCalledTimes(1)
    expect(storage.getItem(RELOGIN_KEY)).toBe(String(time))
  })

  it('does not guess when the storage is unusable: no navigation, the user signs in by hand', async () => {
    const broken = {
      getItem: () => null,
      setItem: () => {
        throw new Error('quota')
      },
      removeItem: () => undefined,
    }
    const navigate = vi.fn()
    fetchMock.mockResolvedValueOnce(ok(user))
    const session = createSession({ navigate, storage: broken, getLocation: () => location })
    startSession(session)
    await session.bootstrap()
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/x').catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
    expect(session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
  })

  it('ignores a 401 that arrives while the session is not signed in', async () => {
    const navigate = vi.fn()
    const session = createSession({ navigate, storage: memory() })
    startSession(session)
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/x').catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
  })

  it('stops listening after the returned stop function is called', async () => {
    const navigate = vi.fn()
    fetchMock.mockResolvedValueOnce(ok(user))
    const session = createSession({ navigate, storage: memory() })
    const stop = startSession(session)
    await session.bootstrap()
    stop()
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/x').catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
  })
})
