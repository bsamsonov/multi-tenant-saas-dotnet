import { useCallback, useEffect, useRef, useState } from 'react'
import { useTenant } from '../tenant/TenantProvider.tsx'
import {
  apiFetch,
  ApiError,
  ModuleNotInPlanError,
  SessionExpiredError,
  TenantMismatchError,
  type ProblemDetails,
} from './http.ts'

export type ResourceStatus =
  | 'idle'
  | 'loading'
  | 'ready'
  /** The plan lacks the module: the tenant provider was told (applyDenial) and the page shows the upgrade prompt. */
  | 'denied'
  /** 403 without a module-not-in-plan problem: the user is not a tenant admin. */
  | 'forbidden'
  | 'notFound'
  /** 400: the server rejected a parameter; `message` carries its text when it sent one. */
  | 'invalid'
  | 'tooMany'
  | 'error'

export interface Resource<T> {
  readonly status: ResourceStatus
  /** The last data that loaded; it stays while a newer request runs (then `busy` is true). */
  readonly data: T | undefined
  /** The request path `data` was loaded for. */
  readonly loadedPath: string | null
  /** A request runs while older data is on screen: that data may belong to other parameters. */
  readonly busy: boolean
  readonly message: string | undefined
  /** Loads again (for "Try again"). */
  reload(): void
}

interface Stored<T> {
  readonly requestKey: string | null
  readonly status: ResourceStatus
  readonly data: T | undefined
  readonly loadedPath: string | null
  readonly message: string | undefined
}

const EMPTY = { requestKey: null, status: 'idle', data: undefined, loadedPath: null, message: undefined } as const

function requestKeyOf(slug: string, planCode: string | null, path: string, reloads: number): string {
  return JSON.stringify([slug, planCode, path, reloads])
}

function isAbort(error: unknown): boolean {
  return typeof error === 'object' && error !== null && (error as { name?: unknown }).name === 'AbortError'
}

/** The first text of a 400 validation problem (`errors: { period: ["..."] }`). */
export function validationMessage(problem: ProblemDetails | undefined): string | undefined {
  const errors = problem?.errors
  if (typeof errors !== 'object' || errors === null) {
    return undefined
  }

  for (const messages of Object.values(errors)) {
    if (Array.isArray(messages) && typeof messages[0] === 'string') {
      return messages[0]
    }
  }

  return undefined
}

/**
 * GETs `path` for the shown tenant and parses the answer. A null path sends nothing.
 *
 * Only the latest request writes: every request has an id and an AbortController, a change of the path, the tenant
 * slug or the plan code (primitives, never the tenant objects) aborts the previous one, and an answer that is not the
 * latest is dropped even when it arrives. Unmounting does the same. A module-not-in-plan answer is reported once to
 * the tenant provider and is not retried.
 */
export function useResource<T>(path: string | null, parse: (value: unknown) => T): Resource<T> {
  const { state, applyDenial } = useTenant()
  const slug = state.status === 'ready' ? state.tenant.slug : null
  const planCode = state.status === 'ready' ? (state.tenant.plan?.code ?? null) : null
  const [reloads, setReloads] = useState(0)
  const [stored, setStored] = useState<Stored<T>>(EMPTY)
  const requestId = useRef(0)
  // Changing identities must not restart the request: the effect reads them through this ref.
  const latest = useRef({ parse, applyDenial })
  latest.current = { parse, applyDenial }

  useEffect(() => {
    if (path === null || slug === null) {
      setStored((prev) => (prev === EMPTY ? prev : EMPTY)) // nothing requested: an old result must not come back
      return
    }

    const id = ++requestId.current
    const controller = new AbortController()
    const requestKey = requestKeyOf(slug, planCode, path, reloads)
    // The request starts: whatever is stored belongs to an older request, even one with the same key (default
    // period, October, default again), so it no longer counts until this request settles. Old data stays as busy.
    setStored((prev) => (prev.requestKey === null ? prev : { ...prev, requestKey: null }))
    const settle = (next: Pick<Stored<T>, 'status' | 'data' | 'message'>) => {
      if (id === requestId.current) {
        setStored({ requestKey, loadedPath: next.data === undefined ? null : path, ...next })
      }
    }

    // The request is made for the slug of this effect run (its dependency), never for whatever the session shows later.
    apiFetch<unknown>(path, { signal: controller.signal, tenant: slug }).then(
      (raw) => {
        if (id !== requestId.current) {
          return
        }

        try {
          settle({ status: 'ready', data: latest.current.parse(raw), message: undefined })
        } catch {
          settle({ status: 'error', data: undefined, message: undefined })
        }
      },
      (error: unknown) => {
        if (id !== requestId.current || isAbort(error)) {
          return
        }

        if (error instanceof SessionExpiredError) {
          settle({ status: 'idle', data: undefined, message: undefined }) // the session layer owns this
        } else if (error instanceof TenantMismatchError) {
          // Another tab switched the tenant: the session reload remounts the page for the new one, nothing is retried here.
          settle({ status: 'error', data: undefined, message: undefined })
        } else if (error instanceof ModuleNotInPlanError) {
          latest.current.applyDenial(error)
          settle({ status: 'denied', data: undefined, message: undefined })
        } else if (error instanceof ApiError && error.status === 403) {
          settle({ status: 'forbidden', data: undefined, message: undefined })
        } else if (error instanceof ApiError && error.status === 404) {
          settle({ status: 'notFound', data: undefined, message: undefined })
        } else if (error instanceof ApiError && error.status === 400) {
          settle({ status: 'invalid', data: undefined, message: validationMessage(error.problem) })
        } else if (error instanceof ApiError && error.status === 429) {
          settle({ status: 'tooMany', data: undefined, message: undefined })
        } else {
          settle({ status: 'error', data: undefined, message: undefined })
        }
      },
    )

    return () => {
      requestId.current++
      controller.abort()
    }
  }, [path, slug, planCode, reloads])

  const reload = useCallback(() => setReloads((n) => n + 1), [])

  if (path === null || slug === null) {
    return { status: 'idle', data: undefined, loadedPath: null, busy: false, message: undefined, reload }
  }

  // The stored result counts only for the request it was made for. Before the effect ran the key differs, and the
  // effect clears the stored key when it starts a request, so until that request settles the page is loading and
  // the older data, if any, is marked busy.
  const current = stored.requestKey === requestKeyOf(slug, planCode, path, reloads)
  const status = current ? stored.status : 'loading'
  return {
    status,
    data: stored.data,
    loadedPath: stored.loadedPath,
    busy: status === 'loading' && stored.data !== undefined,
    message: current ? stored.message : undefined,
    reload,
  }
}
