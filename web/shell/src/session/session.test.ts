import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  createSession,
  loginUrl,
  parseBffUser,
  RELOGIN_KEY,
  RELOGIN_WINDOW_MS,
  SESSION_ENDED_MESSAGE,
  SESSION_FAILED_MESSAGE,
  tenantSwitchedNotice,
  type Session,
} from './session.ts'
import { apiFetch, SessionExpiredError, TENANT_MISMATCH } from '../api/http.ts'

const fetchMock = vi.fn<typeof fetch>()

const user = {
  userId: 'u-1',
  userName: 'alice',
  email: 'alice@example.test',
  tenant: 'bakery-a',
  tenants: ['bakery-a', 'bakery-b'],
  logoutUrl: '/bff/logout?sid=abc',
  isTenantAdmin: false,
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
      isTenantAdmin: false,
    })
  })

  it('takes isTenantAdmin only from a boolean true; missing or malformed means no admin', () => {
    const base = { userId: 'u', tenants: [], logoutUrl: '/bff/logout?sid=1' }

    expect(parseBffUser({ ...base, isTenantAdmin: true }).isTenantAdmin).toBe(true)
    expect(parseBffUser({ ...base, isTenantAdmin: false }).isTenantAdmin).toBe(false)
    expect(parseBffUser(base).isTenantAdmin).toBe(false)
    for (const value of ['true', 1, null, {}, []]) {
      expect(parseBffUser({ ...base, isTenantAdmin: value }).isTenantAdmin).toBe(false)
    }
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

    await expect(apiFetch('/api/platform/me', { tenant: 'bakery-a' })).rejects.toBeInstanceOf(SessionExpiredError)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(navigate).toHaveBeenCalledWith(expectedUrl)
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    expect(session.getState().status).toBe('signedIn')
  })

  it('does not navigate again for further 401s of calls already in flight', async () => {
    const { navigate } = await signedIn()
    fetchMock.mockResolvedValue(unauthorized())

    await Promise.allSettled([apiFetch('/api/a', { tenant: 'bakery-a' }), apiFetch('/api/b', { tenant: 'bakery-a' }), apiFetch('/api/c', { tenant: 'bakery-a' })])

    expect(navigate).toHaveBeenCalledTimes(1)
  })

  it('stops after a second 401 within 30 seconds and shows the message instead of looping', async () => {
    const marker = 100_000 - (RELOGIN_WINDOW_MS - 1)
    const { session, navigate, storage } = await signedIn({ marker })
    fetchMock.mockResolvedValue(unauthorized())

    await expect(apiFetch('/api/platform/me', { tenant: 'bakery-a' })).rejects.toBeInstanceOf(SessionExpiredError)

    expect(navigate).not.toHaveBeenCalled()
    expect(session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
    expect(storage.getItem(RELOGIN_KEY)).toBe(String(marker))
  })

  it('tries again once the previous attempt is 30 seconds old', async () => {
    const { navigate, storage } = await signedIn({ marker: 100_000 - RELOGIN_WINDOW_MS })
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(navigate).toHaveBeenCalledTimes(1)
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
  })

  it('does not loop when the platform keeps answering 401 after a successful bootstrap', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    // The return from the login: a new page, the same sessionStorage, /bff/user succeeds, the API still refuses the token.
    first.stop()
    time += 5_000
    const second = await signedIn({ storage, now: () => time })
    // The bootstrap of the returned page must not clear the marker, or the guard has nothing to compare with.
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(second.navigate).not.toHaveBeenCalled()
    expect(second.session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
  })

  it('navigates again after the return when the previous attempt is older than 30 seconds', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    first.stop()
    time += RELOGIN_WINDOW_MS + 1
    const second = await signedIn({ storage, now: () => time })
    // Bootstrap left the first timestamp in place; only the age decides.
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(second.navigate).toHaveBeenCalledTimes(1)
    expect(storage.getItem(RELOGIN_KEY)).toBe(String(time))
  })

  it('treats a marker from the future (clock set back) as stale', async () => {
    const storage = memory()
    let time = 100_000
    const first = await signedIn({ storage, now: () => time })
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)
    expect(first.navigate).toHaveBeenCalledTimes(1)

    first.stop()
    time -= 60 * 60 * 1000
    const second = await signedIn({ storage, now: () => time })
    expect(storage.getItem(RELOGIN_KEY)).toBe('100000')
    fetchMock.mockResolvedValue(unauthorized())
    await apiFetch('/api/platform/me', { tenant: 'bakery-a' }).catch(() => undefined)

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

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
    expect(session.getState()).toEqual({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
  })

  it('ignores a 401 that arrives while the session is not signed in', async () => {
    const navigate = vi.fn()
    const session = createSession({ navigate, storage: memory() })
    startSession(session)
    fetchMock.mockResolvedValue(unauthorized())

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)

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

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(navigate).not.toHaveBeenCalled()
  })
})

function deferredResponse() {
  let resolve!: (response: Response) => void
  const promise = new Promise<Response>((r) => (resolve = r))
  return { promise, resolve }
}

describe('reload', () => {
  const bakeryB = { ...user, tenant: 'bakery-b' }

  it('asks /bff/user again and stores the answer', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    fetchMock.mockResolvedValueOnce(ok(user)).mockResolvedValueOnce(ok(bakeryB))
    await session.bootstrap()

    await expect(session.reload()).resolves.toBe(true)

    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
  })

  it('is a new request, not joined to a pending bootstrap, and the later answer wins', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    const bootstrap = deferredResponse()
    const reload = deferredResponse()
    fetchMock.mockReturnValueOnce(bootstrap.promise).mockReturnValueOnce(reload.promise)
    const booting = session.bootstrap()

    const reloading = session.reload()
    reload.resolve(ok(bakeryB))
    await reloading
    bootstrap.resolve(ok(user)) // the older request arrives last: it must not win
    await booting

    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
  })

  it('runs one request at a time: a reload asked for during a running one joins it and asks once more', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    fetchMock.mockResolvedValueOnce(ok(user))
    await session.bootstrap()
    const first = deferredResponse()
    fetchMock.mockReturnValueOnce(first.promise).mockResolvedValueOnce(ok(bakeryB))
    const one = session.reload()
    const two = session.reload()
    const three = session.reload()

    expect(fetchMock).toHaveBeenCalledTimes(2) // the start and the first reload; the others wait
    first.resolve(ok(user))

    await expect(Promise.all([one, two, three])).resolves.toEqual([true, true, true])
    expect(fetchMock).toHaveBeenCalledTimes(3) // exactly one more request for the two that joined
    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB }) // the answer that started last wins
  })

  it('keeps the signed-in state and returns false when the reload fails (not 401)', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    fetchMock.mockResolvedValueOnce(ok(user)).mockResolvedValueOnce(new Response(null, { status: 500 }))
    await session.bootstrap()

    await expect(session.reload()).resolves.toBe(false)

    expect(session.getState()).toEqual({ status: 'signedIn', user })
  })

  it('keeps the signed-in state when the payload is not the contract', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    fetchMock.mockResolvedValueOnce(ok(user)).mockResolvedValueOnce(ok({ nope: true }))
    await session.bootstrap()

    await expect(session.reload()).resolves.toBe(false)

    expect(session.getState().status).toBe('signedIn')
  })

  it('turns a failure into the anonymous state only when nothing was loaded yet', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 500 }))

    await expect(session.reload()).resolves.toBe(false)

    expect(session.getState()).toEqual({ status: 'anonymous', message: SESSION_FAILED_MESSAGE })
  })

  it('leaves a 401 to the re-login guard', async () => {
    const navigate = vi.fn()
    const session = createSession({
      storage: memory(),
      navigate,
      now: () => 100_000,
      getLocation: () => ({ pathname: '/crm', search: '', hash: '' }),
    })
    startSession(session)
    fetchMock.mockResolvedValueOnce(ok(user)).mockResolvedValueOnce(unauthorized())
    await session.bootstrap()

    await expect(session.reload()).resolves.toBe(false)

    expect(navigate).toHaveBeenCalledTimes(1)
  })
})

describe('tenant mismatch', () => {
  const mismatch = () =>
    new Response(
      JSON.stringify({ type: TENANT_MISMATCH, title: 'The selected tenant has changed', status: 409, expectedTenant: 'bakery-a', currentTenant: 'bakery-b' }),
      { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
    )

  async function started() {
    const navigate = vi.fn()
    const session = createSession({ storage: memory(), navigate })
    startSession(session)
    fetchMock.mockResolvedValueOnce(ok(user))
    await session.bootstrap()
    return { session, navigate }
  }

  it('reloads once for many simultaneous answers and shows one notice when the tenant changed', async () => {
    const { session } = await started()
    const reload = deferredResponse()
    fetchMock.mockImplementation(async (input) => (String(input) === '/bff/user' ? reload.promise : mismatch()))

    await Promise.allSettled([1, 2, 3, 4].map(() => apiFetch('/api/x', { tenant: 'bakery-a' })))
    reload.resolve(ok({ ...user, tenant: 'bakery-b' }))
    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))

    expect(fetchMock.mock.calls.filter(([input]) => String(input) === '/bff/user')).toHaveLength(2) // the start and one reload
    expect(session.getState()).toEqual({
      status: 'signedIn',
      user: { ...user, tenant: 'bakery-b' },
      notice: tenantSwitchedNotice('bakery-b'),
    })
  })

  it('shows no notice when the reload finds the same tenant, and can reload again later', async () => {
    const { session } = await started()
    fetchMock.mockImplementation(async (input) => (String(input) === '/bff/user' ? ok(user) : mismatch()))

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    await vi.waitFor(() => expect(fetchMock.mock.calls.filter(([input]) => String(input) === '/bff/user')).toHaveLength(2))
    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    await vi.waitFor(() => expect(fetchMock.mock.calls.filter(([input]) => String(input) === '/bff/user')).toHaveLength(3))

    expect(session.getState()).toEqual({ status: 'signedIn', user })
  })

  it('removes the notice with clearNotice', async () => {
    const { session } = await started()
    fetchMock.mockImplementation(async (input) =>
      String(input) === '/bff/user' ? ok({ ...user, tenant: 'bakery-b' }) : mismatch(),
    )
    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))

    session.clearNotice()

    expect(session.getState()).toEqual({ status: 'signedIn', user: { ...user, tenant: 'bakery-b' } })
  })

  /** /bff/user answers come from `replies` in order (the first, the start, is already consumed); other calls get the 409. */
  function routeUser(replies: Array<() => Promise<Response> | Response>) {
    let n = 0
    fetchMock.mockImplementation(async (input) => {
      if (String(input) !== '/bff/user') {
        return mismatch()
      }

      const reply = replies[n++]
      if (!reply) {
        throw new Error('Unexpected /bff/user call')
      }

      return reply()
    })
    return () => n
  }

  const userCalls = () => fetchMock.mock.calls.filter(([input]) => String(input) === '/bff/user')

  it('runs one follow-up reload when a 409 arrives during the reload that answered another tenant', async () => {
    const { session } = await started()
    const first = deferredResponse()
    routeUser([() => first.promise, () => ok({ ...user, tenant: 'bakery-b' })])

    // Another tab switched to bakery-b; the reload starts. Meanwhile the other tab switched back and to bakery-b again.
    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    first.resolve(ok(user)) // the reload answered bakery-a: older than the second 409

    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))
    expect(userCalls()).toHaveLength(3) // the start, the reload and exactly one follow-up
    expect(session.getState()).toEqual({
      status: 'signedIn',
      user: { ...user, tenant: 'bakery-b' },
      notice: tenantSwitchedNotice('bakery-b'),
    })
  })

  it('runs no follow-up when the 409s that arrived during the reload agree with its answer', async () => {
    const { session } = await started()
    const first = deferredResponse()
    routeUser([() => first.promise])

    await Promise.allSettled([1, 2, 3].map(() => apiFetch('/api/x', { tenant: 'bakery-a' })))
    first.resolve(ok({ ...user, tenant: 'bakery-b' }))

    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))
    expect(userCalls()).toHaveLength(2)
  })

  const bakeryB = { ...user, tenant: 'bakery-b' }
  const bakeryC = { ...user, tenant: 'bakery-c', tenants: ['bakery-a', 'bakery-b', 'bakery-c'] }

  it('shows no notice when the 409 of a request in flight starts the chain and the own switch joins it', async () => {
    const { session } = await started()
    const first = deferredResponse()
    routeUser([() => first.promise, () => ok(bakeryB)])

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined) // the chain starts
    const switched = session.reloadAfterSwitch('bakery-b') // the POST completed; the running request may predate it
    first.resolve(ok(user))

    await expect(switched).resolves.toBe(true)
    expect(userCalls()).toHaveLength(3) // the start, the first request and one more after the switch
    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
  })

  it('clears the notice a 409 chain set before the own switch answered, once the switch completes', async () => {
    const { session } = await started()
    routeUser([() => ok(bakeryB), () => ok(bakeryB)])

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice', tenantSwitchedNotice('bakery-b')))
    await expect(session.reloadAfterSwitch('bakery-b')).resolves.toBe(true)

    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
  })

  it('shows the notice for a switch in another tab after the own switch has ended', async () => {
    const { session } = await started()
    routeUser([() => ok(bakeryB), () => ok(bakeryC)])
    await session.reloadAfterSwitch('bakery-b') // the own switch: no notice, the target is settled

    await apiFetch('/api/x', { tenant: 'bakery-b' }).catch(() => undefined)

    await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice', tenantSwitchedNotice('bakery-c')))
  })

  it('announces another tab\'s tenant when the own switch ends elsewhere than it aimed', async () => {
    const { session } = await started()
    routeUser([() => ok(bakeryC)])

    await expect(session.reloadAfterSwitch('bakery-b')).resolves.toBe(true)

    expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryC, notice: tenantSwitchedNotice('bakery-c') })
  })

  describe('the reconcile chain', () => {
    it('reports the own switch as successful when a 409 naming the same tenant arrives and no other request is made (G1)', async () => {
      const { session } = await started()
      const first = deferredResponse()
      // Any request after the first one fails: the 409 naming bakery-b agrees with the answer and must not cause one.
      routeUser([() => first.promise, () => new Response(null, { status: 503 })])

      const switched = session.reloadAfterSwitch('bakery-b')
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined) // refused: the gateway is already on bakery-b
      first.resolve(ok(bakeryB))

      await expect(switched).resolves.toBe(true)
      await new Promise((resolve) => setTimeout(resolve, 0))
      expect(userCalls()).toHaveLength(2)
      expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
    })

    it('keeps the notice when delayed 409s end the chain on another tab\'s tenant, also through a follow-up (G3)', async () => {
      const { session } = await started()
      const first = deferredResponse()
      // The 409s name bakery-b, but another tab already moved on to bakery-c.
      routeUser([() => first.promise, () => ok(bakeryC)])

      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      first.resolve(ok(bakeryC))

      await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))
      await new Promise((resolve) => setTimeout(resolve, 0))
      expect(userCalls()).toHaveLength(3) // the start, the first answer (409s disagree) and one follow-up
      expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryC, notice: tenantSwitchedNotice('bakery-c') })
    })

    it('does not erase the notice when a later confirming chain ends on the same tenant (G3)', async () => {
      const { session } = await started()
      routeUser([() => ok(bakeryC), () => ok(bakeryC)])
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))
      await new Promise((resolve) => setTimeout(resolve, 0))

      await expect(session.reload()).resolves.toBe(true)
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      await vi.waitFor(() => expect(userCalls()).toHaveLength(4))
      await new Promise((resolve) => setTimeout(resolve, 0))

      expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryC, notice: tenantSwitchedNotice('bakery-c') })
    })

    it('does not announce the own switch when its reload failed and a later 409 recovery loads that tenant (G4)', async () => {
      const { session } = await started()
      routeUser([() => new Response(null, { status: 503 }), () => ok(bakeryB)])

      await expect(session.reloadAfterSwitch('bakery-b')).resolves.toBe(false) // the POST succeeded, the reload did not
      expect(session.getState()).toEqual({ status: 'signedIn', user })
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      await vi.waitFor(() => expect(userCalls()).toHaveLength(3))
      await new Promise((resolve) => setTimeout(resolve, 0))

      expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryB })
    })

    it('keeps the signed-in state and the notice when a chain request fails', async () => {
      const { session } = await started()
      routeUser([() => ok(bakeryC), () => new Response(null, { status: 503 })])
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)
      await vi.waitFor(() => expect(session.getState()).toHaveProperty('notice'))
      await new Promise((resolve) => setTimeout(resolve, 0))

      await expect(session.reload()).resolves.toBe(false)

      expect(session.getState()).toEqual({ status: 'signedIn', user: bakeryC, notice: tenantSwitchedNotice('bakery-c') })
    })
  })

  it('stops listening when the session stops', async () => {
    const session = createSession({ storage: memory(), navigate: vi.fn() })
    const stop = session.start()
    fetchMock.mockResolvedValueOnce(ok(user))
    await session.bootstrap()
    stop()
    fetchMock.mockImplementation(async () => mismatch())

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => undefined)

    expect(fetchMock).toHaveBeenCalledTimes(2) // the start and the call itself, no reload
  })
})

describe('navigate', () => {
  it('goes through the injectable navigation', () => {
    const navigate = vi.fn()

    createSession({ storage: memory(), navigate }).navigate('/apps/commerce/app/orders/o1')

    expect(navigate).toHaveBeenCalledWith('/apps/commerce/app/orders/o1')
  })
})
