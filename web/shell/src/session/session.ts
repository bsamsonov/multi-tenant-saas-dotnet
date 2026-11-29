import { apiFetch, onUnauthorized, SessionExpiredError } from '../api/http.ts'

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
  | { readonly status: 'signedIn'; readonly user: BffUser }

export const RELOGIN_KEY = 'onebiz.relogin'
export const RELOGIN_WINDOW_MS = 30_000
export const SESSION_ENDED_MESSAGE = 'Your session has ended. Sign in again.'
export const SESSION_FAILED_MESSAGE = 'Could not load your session. Try again.'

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
  /** Starts listening for 401s of apiFetch. Returns the stop function. */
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
    try {
      const user = parseBffUser(await apiFetch<unknown>('/bff/user'))
      setState({ status: 'signedIn', user })
    } catch (error) {
      setState(
        error instanceof SessionExpiredError
          ? { status: 'anonymous' }
          : { status: 'anonymous', message: SESSION_FAILED_MESSAGE },
      )
    }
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
    start: () => onUnauthorized(handleUnauthorized),
  }
}
