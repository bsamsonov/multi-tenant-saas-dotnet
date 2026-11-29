import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { apiFetch, ApiError, postJson, SessionExpiredError, type ModuleNotInPlanError } from '../api/http.ts'
import type { ModuleInfo } from '../modules.ts'
import { useSession } from '../session/SessionProvider.tsx'
import { moduleAccess, type ModuleAccess } from './access.ts'
import { parsePlans, parseTenant } from './parsers.ts'
import type { Plan, Tenant } from './types.ts'

function sameTenantAndPlan(a: Tenant, b: Tenant): boolean {
  return a.slug === b.slug && (a.plan?.code ?? null) === (b.plan?.code ?? null)
}

const SUPERSEDED = Symbol('superseded')

export const TENANT_FAILED_MESSAGE = 'Could not load your workspace data.'

export type TenantState =
  | { readonly status: 'loading' }
  | {
      readonly status: 'ready'
      readonly tenant: Tenant
      readonly plans: readonly Plan[]
      /** Modules the server refused (entitlement -> the plan code it suggested), until the plan or tenant changes. */
      readonly denied: Readonly<Record<string, string | null>>
    }
  | { readonly status: 'noTenant' }
  | { readonly status: 'error'; readonly message: string }

/** What a plan change came to; the page maps it to a message. */
export type ChangePlanResult =
  | { readonly status: 'changed' }
  /** The answer was for another tenant than the one on screen: it was dropped and the shell reloaded. */
  | { readonly status: 'tenantChanged' }
  /** Another plan change is still running: nothing was sent. */
  | { readonly status: 'busy' }
  | { readonly status: 'sessionExpired' }
  /** 409: already on this plan. `reloaded` tells whether the fresh data was stored. */
  | { readonly status: 'conflict'; readonly reloaded: boolean }
  | { readonly status: 'forbidden' }
  | { readonly status: 'tooMany' }
  | { readonly status: 'failed' }

export interface TenantContextValue {
  readonly state: TenantState
  /**
   * Reloads the tenant and the plans. In `ready` it happens in the background (the data stays on screen).
   * Resolves to true when fresh data was stored.
   */
  refresh(): Promise<boolean>
  /** True while a plan change runs, on any route: every upgrade button is disabled. */
  readonly planChangePending: boolean
  /** A 403 module-not-in-plan from an API: the module is locked at once (the server's upgradeTo wins). */
  applyDenial(error: ModuleNotInPlanError): void
  /** Drops the denial of one module so its page loads once more; a new 403 locks it again (no automatic retry). */
  retryModule(entitlement: string): void
  /** Changes the plan; refuses to start while another change is pending. A 200 replaces the tenant. */
  changePlan(planCode: string): Promise<ChangePlanResult>
  /** Access of the module for the current tenant; `open` until the tenant data is ready. */
  accessOf(module: ModuleInfo): ModuleAccess
}

const TenantContext = createContext<TenantContextValue | undefined>(undefined)

export function TenantProvider({ children }: { children: ReactNode }) {
  const session = useSession()
  const slug = session.status === 'signedIn' ? session.user.tenant : undefined
  const signedIn = session.status === 'signedIn'
  const [state, setState] = useState<TenantState>({ status: 'loading' })
  const stateRef = useRef(state)
  stateRef.current = state
  // Only the latest request may write: an older answer must not overwrite a newer plan.
  const requestId = useRef(0)
  // The latest load call and its promise: a superseded load resolves to the outcome of the newer one.
  const loadSeq = useRef(0)
  const latestLoad = useRef<Promise<boolean> | null>(null)

  const attempt = useCallback(async (background: boolean, clearDenied: boolean): Promise<boolean | typeof SUPERSEDED> => {
    const id = ++requestId.current
    if (!background) {
      setState({ status: 'loading' })
    }

    try {
      const [tenantRaw, plansRaw] = await Promise.all([
        apiFetch<unknown>('/api/platform/tenant'),
        apiFetch<unknown>('/api/platform/plans'),
      ])
      const tenant = parseTenant(tenantRaw)
      const plans = parsePlans(plansRaw)
      if (id === requestId.current) {
        setState((prev) => ({
          status: 'ready',
          tenant,
          plans,
          // A background refresh of the same tenant on the same plan keeps what the server refused: the gateway
          // and the platform may disagree for a moment, and dropping the denial would reopen the module, remount
          // its page and loop on the same 403. A plan change, a foreground load or a refresh the user asked for
          // (`clearDenied`) starts clean: the module may retry once, and a new denial needs another click.
          denied:
            background && !clearDenied && prev.status === 'ready' && sameTenantAndPlan(prev.tenant, tenant)
              ? prev.denied
              : {},
        }))
        return true
      }

      return SUPERSEDED
    } catch (error) {
      if (id !== requestId.current) {
        return SUPERSEDED
      }

      if (error instanceof SessionExpiredError) {
        return false // the session layer owns an expired session
      }

      if (background) {
        return false // keep what is on screen
      }

      setState(
        error instanceof ApiError && error.status === 400
          ? { status: 'noTenant' }
          : { status: 'error', message: TENANT_FAILED_MESSAGE },
      )
      return false
    }
  }, [])

  const load = useCallback(
    (background: boolean, clearDenied = false): Promise<boolean> => {
      const seq = ++loadSeq.current
      const promise = (async () => {
        const result = await attempt(background, clearDenied)
        if (result !== SUPERSEDED) {
          return result
        }

        // Superseded by a newer load: report what ends up on screen. Without a newer load (the state was
        // replaced by a plan change or the provider was reset) there is nothing fresh to report.
        return loadSeq.current !== seq && latestLoad.current ? latestLoad.current : false
      })()
      latestLoad.current = promise
      return promise
    },
    [attempt],
  )

  useEffect(() => {
    if (!signedIn) {
      requestId.current++
      setState({ status: 'loading' })
      return
    }

    if (slug === null || slug === undefined) {
      requestId.current++
      setState({ status: 'noTenant' })
      return
    }

    void load(false)
    return () => {
      requestId.current++
    }
  }, [signedIn, slug, load])

  const refresh = useCallback((): Promise<boolean> => {
    if (!signedIn || slug === null || slug === undefined) {
      return Promise.resolve(false)
    }

    return load(stateRef.current.status === 'ready')
  }, [signedIn, slug, load])

  const applyDenial = useCallback(
    (error: ModuleNotInPlanError) => {
      setState((prev) =>
        prev.status === 'ready' ? { ...prev, denied: { ...prev.denied, [error.module]: error.upgradeTo } } : prev,
      )

      void refresh()
    },
    [refresh],
  )

  const retryModule = useCallback((entitlement: string) => {
    setState((prev) => {
      if (prev.status !== 'ready' || !Object.hasOwn(prev.denied, entitlement)) {
        return prev
      }

      const denied = { ...prev.denied }
      delete denied[entitlement]
      return { ...prev, denied }
    })
  }, [])

  const [planChangePending, setPlanChangePending] = useState(false)
  const planChangeRunning = useRef(false)

  const changePlan = useCallback(
    async (planCode: string): Promise<ChangePlanResult> => {
      if (planChangeRunning.current) {
        return { status: 'busy' }
      }

      planChangeRunning.current = true
      const before = stateRef.current
      const shownSlug = before.status === 'ready' ? before.tenant.slug : null
      setPlanChangePending(true)
      try {
        const tenant = parseTenant(await postJson<unknown>('/api/platform/subscription', { planCode }))
        const current = stateRef.current
        if (shownSlug === null || current.status !== 'ready' || tenant.slug !== shownSlug) {
          // The session may now belong to another tenant: do not store the answer, load what the session has.
          await load(false)
          return { status: 'tenantChanged' }
        }

        requestId.current++
        setState({ ...current, tenant, denied: {} })
        return { status: 'changed' }
      } catch (error) {
        if (error instanceof SessionExpiredError) {
          return { status: 'sessionExpired' }
        }

        if (error instanceof ApiError && error.status === 409) {
          // The user asked for this plan, so the refreshed state is a fresh start: a stale denial must not
          // keep the module locked until a page reload.
          const reloadable = signedIn && slug !== null && slug !== undefined
          return {
            status: 'conflict',
            reloaded: reloadable ? await load(stateRef.current.status === 'ready', true) : false,
          }
        }

        if (error instanceof ApiError && error.status === 403) {
          return { status: 'forbidden' }
        }

        if (error instanceof ApiError && error.status === 429) {
          return { status: 'tooMany' }
        }

        return { status: 'failed' }
      } finally {
        planChangeRunning.current = false
        setPlanChangePending(false)
      }
    },
    [load, signedIn, slug],
  )

  const accessOf = useCallback(
    (module: ModuleInfo): ModuleAccess => {
      if (state.status !== 'ready') {
        return { state: 'open' }
      }

      const key = module.entitlement
      if (key !== null && Object.hasOwn(state.denied, key)) {
        const code = state.denied[key] ?? null
        const plan = code === null ? undefined : state.plans.find((p) => p.code === code)
        return { state: 'locked', upgradeTo: code === null ? null : { code, name: plan?.name ?? code } }
      }

      return moduleAccess(module, state.tenant, state.plans)
    },
    [state],
  )

  const value = useMemo(
    () => ({ state, refresh, planChangePending, applyDenial, retryModule, changePlan, accessOf }),
    [state, refresh, planChangePending, applyDenial, retryModule, changePlan, accessOf],
  )

  return <TenantContext value={value}>{children}</TenantContext>
}

export function useTenant(): TenantContextValue {
  const value = useContext(TenantContext)
  if (!value) {
    throw new Error('useTenant must be used inside <TenantProvider>.')
  }

  return value
}
