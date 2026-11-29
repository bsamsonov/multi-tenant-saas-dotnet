import { apiFetch, onTenantMismatch, onUnauthorized, SessionExpiredError } from '../api/http.ts'

/** What GET /bff/user returns. */
export interface BffUser {
  readonly userId: string
  readonly userName: string | null
  readonly email: string | null
  readonly tenant: string | null
  readonly tenants: readonly string[]
  readonly logoutUrl: string
}

export type SessionState =
  | { readonly status: 'loading' }
  | { readonly status: 'anonymous'; readonly message?: string }
  | {
      readonly status: 'signedIn'
      readonly user: BffUser
      /** Shown in the top bar after another tab changed the tenant (see `tenantSwitchedNotice`); absent otherwise. */
      readonly notice?: string
    }

export const RELOGIN_KEY = 'onebiz.relogin'
export const RELOGIN_WINDOW_MS = 30_000
export const SESSION_ENDED_MESSAGE = 'Your session has ended. Sign in again.'
export const SESSION_FAILED_MESSAGE = 'Could not load your session. Try again.'

/** The top-bar notice after a tenant-mismatch reload found that another tab switched the tenant. */
export const tenantSwitchedNotice = (slug: string) =>
  `The tenant was switched in another tab. You are now working in ${slug}.`

export interface BrowserLocation {
  readonly pathname: string
  readonly search: string
  readonly hash: string
}

/** The login URL that brings the user back to where they are: local by construction, always encoded. */
export function loginUrl(location: BrowserLocation): string {
  return `/bff/login?returnUrl=${encodeURIComponent(location.pathname + location.search + location.hash)}`
}

function isStringOrNull(value: unknown): value is string | null | undefined {
  return value === null || value === undefined || typeof value === 'string'
}

/** Validates the /bff/user payload; throws when its shape is not the contract. */
export function parseBffUser(value: unknown): BffUser {
  if (typeof value !== 'object' || value === null) {
    throw new Error('Unexpected /bff/user payload.')
  }

  const v = value as Record<string, unknown>
  const { userId, userName, email, tenant, tenants, logoutUrl } = v
  if (
    typeof userId !== 'string' ||
    typeof logoutUrl !== 'string' ||
    !isStringOrNull(userName) ||
    !isStringOrNull(email) ||
    !isStringOrNull(tenant) ||
    !Array.isArray(tenants) ||
    !tenants.every((t) => typeof t === 'string')
  ) {
    throw new Error('Unexpected /bff/user payload.')
  }

  return {
    userId,
    userName: userName ?? null,
    email: email ?? null,
    tenant: tenant ?? null,
    tenants: tenants as string[],
    logoutUrl,
  }
}

export interface SessionOptions {
  /** Top-level navigation. Default: window.location.assign. */
  readonly navigate?: (url: string) => void
  readonly storage?: Pick<Storage, 'getItem' | 'setItem'>
  readonly now?: () => number
  readonly getLocation?: () => BrowserLocation
}

export interface Session {
  getState(): SessionState
  subscribe(listener: () => void): () => void
  /** Loads GET /bff/user once; concurrent calls share the request. */
  bootstrap(): Promise<void>
  /**
   * Loads GET /bff/user again with a new request (never joined to an older one) and stores the answer. The latest
   * reload wins: an older answer that arrives later is dropped. A failure other than 401 keeps the signed-in state
   * and resolves to false (unlike `bootstrap`, which turns a failure into anonymous). Resolves to true when the
   * state holds the latest user.
   */
  reload(): Promise<boolean>
  /** Removes the tenant-switched notice. */
  clearNotice(): void
  /** Top-level navigation through the injectable `navigate` option. */
  navigate(url: string): void
  /**
   * Starts listening for 401s and tenant-mismatch 409s of apiFetch. Any number of mismatches that arrive while a
   * reload runs cause that one reload. Returns the stop function.
   */
  start(): () => void
}

export function createSession(options: SessionOptions = {}): Session {
  const navigate = options.navigate ?? ((url: string) => window.location.assign(url))
  const now = options.now ?? (() => Date.now())
  const getLocation = options.getLocation ?? (() => window.location)
  const getStorage = () => options.storage ?? window.sessionStorage

  let state: SessionState = { status: 'loading' }
  let redirecting = false
  let pending: Promise<void> | undefined
  // Every /bff/user request (bootstrap or reload) takes a number; only the latest one may write.
  let userRequests = 0
  let latestReload: Promise<boolean> | undefined
  let mismatchReload: Promise<boolean> | undefined
  const listeners = new Set<() => void>()

  function setState(next: SessionState) {
    state = next
    for (const listener of [...listeners]) {
      listener()
    }
  }

  function readMarker(): number | undefined {
    try {
      const raw = getStorage().getItem(RELOGIN_KEY)
      const at = raw === null ? Number.NaN : Number(raw)
      return Number.isFinite(at) ? at : undefined
    } catch {
      return undefined
    }
  }

  function writeMarker(at: number): boolean {
    try {
      getStorage().setItem(RELOGIN_KEY, String(at))
      return true
    } catch {
      return false
    }
  }

  // A negative age is a marker from the future (the clock was set back): it proves nothing, so it is stale.
  const isRecent = (age: number) => age >= 0 && age < RELOGIN_WINDOW_MS

  function handleUnauthorized() {
    // Only an established session can expire. During bootstrap a 401 just means "anonymous".
    // After the first 401 the page is on its way to the login: later 401s of calls in flight are not new attempts.
    if (state.status !== 'signedIn' || redirecting) {
      return
    }

    const at = now()
    const previous = readMarker()
    // The guard is purely time-based: a successful bootstrap never clears the marker, otherwise a platform that accepts
    // /bff/user but rejects API calls would send the user through the login forever.
    // Without a working marker the loop guard cannot work, so the safe choice is to stop and let the user act.
    if ((previous !== undefined && isRecent(at - previous)) || !writeMarker(at)) {
      setState({ status: 'anonymous', message: SESSION_ENDED_MESSAGE })
      return
    }

    redirecting = true
    navigate(loginUrl(getLocation()))
  }

  async function load() {
    const id = ++userRequests
    try {
      const user = parseBffUser(await apiFetch<unknown>('/bff/user'))
      if (id === userRequests) {
        setState({ status: 'signedIn', user })
      }
    } catch (error) {
      if (id === userRequests) {
        setState(
          error instanceof SessionExpiredError
            ? { status: 'anonymous' }
            : { status: 'anonymous', message: SESSION_FAILED_MESSAGE },
        )
      }
    }
  }

  function reload(): Promise<boolean> {
    const id = ++userRequests
    // A superseded reload reports what the newer reload ends up with (a bootstrap that superseded it has no promise).
    const newest = async (): Promise<boolean> =>
      latestReload === undefined || latestReload === run ? false : latestReload
    const run: Promise<boolean> = (async () => {
      try {
        const user = parseBffUser(await apiFetch<unknown>('/bff/user'))
        if (id !== userRequests) {
          return await newest()
        }

        setState({ status: 'signedIn', user })
        return true
      } catch (error) {
        if (id !== userRequests) {
          return await newest()
        }

        // A 401 went through handleUnauthorized already. Any other failure keeps a signed-in session as it is.
        if (state.status !== 'signedIn') {
          setState(
            error instanceof SessionExpiredError
              ? { status: 'anonymous' }
              : { status: 'anonymous', message: SESSION_FAILED_MESSAGE },
          )
        }

        return false
      }
    })()
    latestReload = run
    return run
  }

  function handleTenantMismatch() {
    // One reload serves every mismatch that arrives while it runs; the notice is shown once, and only when the tenant
    // really changed (a late answer for a request started before this tab's own switch finds no change).
    if (state.status !== 'signedIn' || mismatchReload) {
      return
    }

    const before = state.user.tenant
    mismatchReload = reload()
      .then((reloaded) => {
        if (reloaded && state.status === 'signedIn' && state.user.tenant !== null && state.user.tenant !== before) {
          setState({ ...state, notice: tenantSwitchedNotice(state.user.tenant) })
        }

        return reloaded
      })
      .finally(() => {
        mismatchReload = undefined
      })
  }

  return {
    getState: () => state,
    subscribe(listener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    bootstrap() {
      pending ??= load().finally(() => {
        pending = undefined
      })
      return pending
    },
    reload,
    clearNotice() {
      if (state.status === 'signedIn' && state.notice !== undefined) {
        setState({ status: 'signedIn', user: state.user })
      }
    },
    navigate,
    start() {
      const stopUnauthorized = onUnauthorized(handleUnauthorized)
      const stopMismatch = onTenantMismatch(handleTenantMismatch)
      return () => {
        stopUnauthorized()
        stopMismatch()
      }
    },
  }
}
