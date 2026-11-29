import { apiFetch, onTenantMismatch, onUnauthorized, SessionExpiredError, type TenantMismatchError } from '../api/http.ts'

/** What GET /bff/user returns. */
export interface BffUser {
  readonly userId: string
  readonly userName: string | null
  readonly email: string | null
  readonly tenant: string | null
  readonly tenants: readonly string[]
  readonly logoutUrl: string
  /** A hint for which links to show (the gateway checks the role itself); false when the payload does not say. */
  readonly isTenantAdmin: boolean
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
    isTenantAdmin: v.isTenantAdmin === true,
  }
}

export interface SessionOptions {
  /** Top-level navigation. Default: window.location.assign. */
  readonly navigate?: (url: string) => void
  /** Top-level navigation that replaces the current history entry. Default: window.location.replace. */
  readonly replace?: (url: string) => void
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
   * Loads GET /bff/user again and stores the answer, through the one reconcile chain: a call made while the chain
   * runs joins it (and makes it ask once more, so the answer is not older than the call). A failure other than 401
   * keeps the signed-in state and resolves to false (unlike `bootstrap`, which turns a failure into anonymous).
   * Resolves to true when the chain's last answer was stored.
   */
  reload(): Promise<boolean>
  /**
   * The user switched the tenant in this tab and `POST /bff/tenant` succeeded for `tenant`: remembers it as the local
   * target (a chain that ends on it never shows "switched in another tab") and reconciles. Resolves like `reload`.
   */
  reloadAfterSwitch(tenant: string): Promise<boolean>
  /** Removes the tenant-switched notice. */
  clearNotice(): void
  /** Top-level navigation through the injectable `navigate` option. */
  navigate(url: string): void
  /** Top-level navigation that replaces the current history entry (Back does not return to this page), through the injectable `replace` option. */
  replace(url: string): void
  /**
   * Starts listening for 401s and tenant-mismatch 409s of apiFetch. A mismatch starts the reconcile chain, or is recorded
   * on the running one, which asks once more when a 409 named a tenant other than the one its answer showed (never two
   * requests in flight). Returns the stop function.
   */
  start(): () => void
}

/** What one reconcile chain remembers while it runs. */
interface Chain {
  promise: Promise<boolean>
  /** The tenant shown when the chain started. */
  readonly before: string | null
  /** A switch POST completed, or a reload was asked for, since the running request started: its answer may be older. */
  askAgain: boolean
  /** A 409 or a local switch took part: only then can a change of tenant be announced (a plain reload never announces). */
  announce: boolean
  /** The tenants that 409s reported as current since the running request started. */
  seen: (string | null)[]
}

export function createSession(options: SessionOptions = {}): Session {
  const navigate = options.navigate ?? ((url: string) => window.location.assign(url))
  const replace = options.replace ?? ((url: string) => window.location.replace(url))
  const now = options.now ?? (() => Date.now())
  const getLocation = options.getLocation ?? (() => window.location)
  const getStorage = () => options.storage ?? window.sessionStorage

  let state: SessionState = { status: 'loading' }
  let redirecting = false
  let pending: Promise<void> | undefined
  // Every /bff/user request (bootstrap or reload) takes a number; only the latest one may write.
  let userRequests = 0
  // The one reconcile chain: every re-read of /bff/user after the bootstrap runs in it, one request at a time.
  let chain: Chain | undefined
  // The tenant of this tab's own successful switch, until a chain ends on it (see `finishChain`).
  let localTarget: string | undefined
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

  /** Every re-read after the bootstrap: starts the chain, or records the trigger on the running one and joins it. */
  function reconcile(trigger: 'reload' | 'switch' | { readonly mismatch: string | null }): Promise<boolean> {
    if (chain) {
      if (typeof trigger === 'object') {
        chain.seen.push(trigger.mismatch)
      } else {
        chain.askAgain = true
      }

      chain.announce ||= trigger !== 'reload'

      return chain.promise
    }

    const started: Chain = {
      before: shownTenant(),
      announce: trigger !== 'reload',
      askAgain: false,
      seen: [],
      promise: Promise.resolve(false),
    }
    chain = started
    started.promise = runChain(started)
    return started.promise
  }

  const shownTenant = () => (state.status === 'signedIn' ? state.user.tenant : null)

  /** One GET /bff/user; the answer is stored (the notice stays as it is) unless a newer request took over. */
  async function fetchUser(): Promise<{ user: BffUser } | undefined> {
    const id = ++userRequests
    try {
      const user = parseBffUser(await apiFetch<unknown>('/bff/user'))
      if (id === userRequests) {
        setState(state.status === 'signedIn' && state.notice !== undefined ? { status: 'signedIn', user, notice: state.notice } : { status: 'signedIn', user })
      }

      return { user }
    } catch (error) {
      // A 401 went through handleUnauthorized already. Any other failure keeps a signed-in session as it is.
      if (id === userRequests && state.status !== 'signedIn') {
        setState(
          error instanceof SessionExpiredError
            ? { status: 'anonymous' }
            : { status: 'anonymous', message: SESSION_FAILED_MESSAGE },
        )
      }

      return undefined
    }
  }

  async function runChain(c: Chain): Promise<boolean> {
    try {
      for (;;) {
        c.askAgain = false
        c.seen = []
        const answer = await fetchUser()
        if (!answer) {
          return false // the signed-in state, the notice and the local target stay as they are
        }

        // One more request when a switch completed or a reload was asked for during this one, or a 409 named a tenant
        // other than the one just answered; 409s that agree with the answer cost nothing.
        if (c.askAgain || c.seen.some((tenant) => tenant !== answer.user.tenant)) {
          continue
        }

        finishChain(c)
        return true
      }
    } finally {
      chain = undefined // in the same tick as the end: a trigger after this starts a new chain
    }
  }

  /** The notice is decided here, once, from where the chain ended; intermediate answers never touch it. */
  function finishChain(c: Chain) {
    if (state.status !== 'signedIn' || state.user.tenant === null) {
      return
    }

    const final = state.user.tenant
    if (final === localTarget) {
      localTarget = undefined
      session.clearNotice()
      return
    }

    // A chain that ended on another tenant than this tab's own target settles that target.
    localTarget = undefined
    if (c.announce && final !== c.before) {
      setState({ ...state, notice: tenantSwitchedNotice(final) })
    }
  }

  function handleTenantMismatch(error: TenantMismatchError) {
    if (state.status !== 'signedIn') {
      return
    }

    void reconcile({ mismatch: error.currentTenant })
  }

  const session: Session = {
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
    reload: () => reconcile('reload'),
    reloadAfterSwitch(tenant) {
      localTarget = tenant
      return reconcile('switch')
    },
    clearNotice() {
      if (state.status === 'signedIn' && state.notice !== undefined) {
        setState({ status: 'signedIn', user: state.user })
      }
    },
    navigate,
    replace,
    start() {
      const stopUnauthorized = onUnauthorized(handleUnauthorized)
      const stopMismatch = onTenantMismatch(handleTenantMismatch)
      return () => {
        stopUnauthorized()
        stopMismatch()
      }
    },
  }

  return session
}
