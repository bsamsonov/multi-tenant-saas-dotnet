// The only way the shell talks to the server: same-origin calls to the gateway's BFF (/bff, /api).
// The browser holds just the session cookie; every call carries X-CSRF: 1, which a cross-site page cannot add.

export const MODULE_NOT_IN_PLAN = 'https://onebiz.dev/problems/module-not-in-plan'

export interface ProblemDetails {
  readonly type?: string
  readonly title?: string
  readonly status?: number
  readonly detail?: string
  readonly [extension: string]: unknown
}

/** The server answered with an error status. */
export class ApiError extends Error {
  readonly status: number
  readonly problem: ProblemDetails | undefined

  constructor(status: number, problem?: ProblemDetails) {
    super(problem?.title ?? problem?.detail ?? `Request failed with status ${status}.`)
    this.name = 'ApiError'
    this.status = status
    this.problem = problem
  }

  get detail(): string | undefined {
    return this.problem?.detail
  }
}

/** 401: the server session is gone (or never existed). */
export class SessionExpiredError extends Error {
  constructor() {
    super('The session has expired.')
    this.name = 'SessionExpiredError'
  }
}

/** 403 problem+json from the entitlement check: the tenant's plan does not include the module. */
export class ModuleNotInPlanError extends ApiError {
  readonly module: string
  readonly currentPlan: string | null
  readonly upgradeTo: string | null
  readonly upgradeUrl: string

  constructor(
    problem: ProblemDetails,
    fields: { module: string; currentPlan: string | null; upgradeTo: string | null; upgradeUrl: string },
  ) {
    super(403, problem)
    this.name = 'ModuleNotInPlanError'
    this.module = fields.module
    this.currentPlan = fields.currentPlan
    this.upgradeTo = fields.upgradeTo
    this.upgradeUrl = fields.upgradeUrl
  }
}

export interface ApiInit extends Omit<RequestInit, 'credentials' | 'body'> {
  /** Sent as a JSON body (with Content-Type: application/json). */
  readonly json?: unknown
  readonly body?: BodyInit | null
}

type UnauthorizedListener = () => void

const unauthorizedListeners = new Set<UnauthorizedListener>()

/** Called on every 401 before apiFetch rejects. The session module uses it to decide about re-login. */
export function onUnauthorized(listener: UnauthorizedListener): () => void {
  unauthorizedListeners.add(listener)
  return () => {
    unauthorizedListeners.delete(listener)
  }
}

function assertSameOriginPath(path: string): void {
  // "//host" and "/\host" are protocol-relative to a browser; anything without a leading "/" is absolute or relative to the page.
  if (!path.startsWith('/') || path.startsWith('//') || path.startsWith('/\\')) {
    throw new Error(`apiFetch accepts same-origin paths starting with a single "/": ${path}`)
  }
}

export async function apiFetch<T = unknown>(path: string, init: ApiInit = {}): Promise<T> {
  assertSameOriginPath(path)

  const { json, headers: callerHeaders, ...rest } = init
  const headers = new Headers(callerHeaders)
  if (!headers.has('Accept')) {
    headers.set('Accept', 'application/json')
  }
  headers.set('X-CSRF', '1')

  let body = rest.body
  if (json !== undefined) {
    body = JSON.stringify(json)
    if (!headers.has('Content-Type')) {
      headers.set('Content-Type', 'application/json')
    }
  }

  const response = await fetch(path, { ...rest, body, headers, credentials: 'same-origin' })

  if (response.status === 401) {
    for (const listener of [...unauthorizedListeners]) {
      listener()
    }
    throw new SessionExpiredError()
  }

  if (!response.ok) {
    throw await toApiError(response)
  }

  if (response.status === 204) {
    return undefined as T
  }

  const text = await response.text()
  return (text === '' ? undefined : JSON.parse(text)) as T
}

export function postJson<T = unknown>(path: string, json: unknown, init: ApiInit = {}): Promise<T> {
  return apiFetch<T>(path, { ...init, method: 'POST', json })
}

async function toApiError(response: Response): Promise<ApiError> {
  const problem = await readProblem(response)
  if (response.status === 403 && problem?.type === MODULE_NOT_IN_PLAN) {
    const { module, currentPlan, upgradeTo, upgradeUrl } = problem
    if (
      typeof module === 'string' &&
      typeof upgradeUrl === 'string' &&
      isStringOrNull(currentPlan) &&
      isStringOrNull(upgradeTo)
    ) {
      return new ModuleNotInPlanError(problem, {
        module,
        currentPlan: currentPlan ?? null,
        upgradeTo: upgradeTo ?? null,
        upgradeUrl,
      })
    }
  }

  return new ApiError(response.status, problem)
}

function isStringOrNull(value: unknown): value is string | null | undefined {
  return value === null || value === undefined || typeof value === 'string'
}

async function readProblem(response: Response): Promise<ProblemDetails | undefined> {
  const contentType = response.headers.get('Content-Type') ?? ''
  if (!/^application\/problem\+json\s*(;|$)/i.test(contentType)) {
    return undefined
  }

  try {
    const value: unknown = await response.json()
    return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as ProblemDetails) : undefined
  } catch {
    return undefined
  }
}
