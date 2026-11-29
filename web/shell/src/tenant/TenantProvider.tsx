import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import {
  apiFetch,
  ApiError,
  postJson,
  SessionExpiredError,
  TenantMismatchError,
  type ModuleNotInPlanError,
} from '../api/http.ts'
import type { ModuleInfo } from '../modules.ts'
import { useSession, useSessionApi } from '../session/SessionProvider.tsx'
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
  /**
   * The session's tenant is no longer the one the change was made for (another tab switched): the answer, or the
   * refusal (409 tenant-mismatch), was dropped and nothing changed locally. The session reload shows the new tenant.
   */
  | { readonly status: 'tenantChanged' }
  /** Another plan change is still running: nothing was sent. */
  | { readonly status: 'busy' }
  | { readonly status: 'sessionExpired' }
  /** 409: already on this plan. `reloaded` tells whether the fresh data was stored. */
  | { readonly status: 'conflict'; readonly reloaded: boolean }
  | { readonly status: 'forbidden' }
  | { readonly status: 'tooMany' }
  | { readonly status: 'failed' }

/** What a tenant switch came to; the switcher and the deep link map it to a message. */
export type SwitchTenantResult =
  /** The server switched and the session was reloaded; `tenant` is what the session shows now (another tab may have switched again). */
  | { readonly status: 'switched'; readonly tenant: string | null }
  /** A switch or a plan change is still running: nothing was sent. */
  | { readonly status: 'busy' }
  | { readonly status: 'sessionExpired' }
  /** 403: not a member of that tenant; the selection did not change. */
  | { readonly status: 'forbidden' }
  | { readonly status: 'failed' }

export interface TenantContextValue {
  readonly state: TenantState
  /**
   * Reloads the tenant and the plans. In `ready` it happens in the background (the data stays on screen).
   * Resolves to true when fresh data was stored.
   */
  refresh(): Promise<boolean>
  /** True while a plan change runs, on any route: every upgrade button and the tenant switcher are disabled. */
  readonly planChangePending: boolean
  /** True while a tenant switch runs, on any route: the switcher, the deep-link button and every upgrade button are disabled. */
  readonly switchPending: boolean
  /**
   * Switches the session's tenant (`POST /bff/tenant`), then reloads the session; the tenant shown afterwards is the one
   * that reload returned. Refuses to start while another switch or a plan change is pending.
   */
  switchTenant(tenant: string): Promise<SwitchTenantResult>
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
  const sessionApi = useSessionApi()
  const slug = session.status === 'signedIn' ? session.user.tenant : undefined
  const signedIn = session.status === 'signedIn'
  const [stored, setState] = useState<TenantState>({ status: 'loading' })
  // Data of another tenant than the session's never reaches a reader: right after a slug change (and before the
  // effect below reloads) the shell is loading, not showing the old tenant.
  const state = useMemo<TenantState>(
    () => (stored.status === 'ready' && stored.tenant.slug !== slug ? { status: 'loading' } : stored),
    [stored, slug],
  )
  const stateRef = useRef(state)
  stateRef.current = state
  // The session's tenant now, for answers that arrive later: they are stored only while it is still the one they were made for.
  const slugRef = useRef(slug ?? null)
  slugRef.current = slug ?? null
  // Counts the changes of the session's tenant, so A -> B -> A is two. A slug alone cannot tell a request that started
  // before that round trip from one that started after it; the generation can.
  const generation = useRef(0)
  const generationSlug = useRef(slug ?? null)
  if (generationSlug.current !== (slug ?? null)) {
    generationSlug.current = slug ?? null
    generation.current++
  }
  // Only the latest request may write: an older answer must not overwrite a newer plan.
  const requestId = useRef(0)
  // The latest load call and its promise: a superseded load resolves to the outcome of the newer one.
  const loadSeq = useRef(0)
  const latestLoad = useRef<Promise<boolean> | null>(null)

  const attempt = useCallback(async (
    shownSlug: string,
    background: boolean,
    clearDenied: boolean,
  ): Promise<boolean | typeof SUPERSEDED> => {
    const id = ++requestId.current
    if (!background) {
      setState({ status: 'loading' })
    }

    try {
      const [tenantRaw, plansRaw] = await Promise.all([
        apiFetch<unknown>('/api/platform/tenant', { tenant: shownSlug }),
        apiFetch<unknown>('/api/platform/plans', { tenant: null }), // the catalog does not depend on the tenant
      ])
      const tenant = parseTenant(tenantRaw)
      const plans = parsePlans(plansRaw)
      if (tenant.slug !== shownSlug) {
        // The gateway's precondition makes this impossible; if it happens anyway the data is not stored under another slug.
        throw new Error('The tenant answer does not belong to the tenant it was requested for.')
      }

      // Request ids drop an older answer even when the slug came back (A, B, A); the slug check is the second guard.
      if (id === requestId.current && slugRef.current === shownSlug) {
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
    (shownSlug: string, background: boolean, clearDenied = false): Promise<boolean> => {
      const seq = ++loadSeq.current
      const promise = (async () => {
        const result = await attempt(shownSlug, background, clearDenied)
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

    void load(slug, false)
    return () => {
      requestId.current++
    }
  }, [signedIn, slug, load])

  const refresh = useCallback((): Promise<boolean> => {
    if (!signedIn || slug === null || slug === undefined) {
      return Promise.resolve(false)
    }

    return load(slug, stateRef.current.status === 'ready')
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
  const [switchPending, setSwitchPending] = useState(false)
  const switchRunning = useRef(false)

  const changePlan = useCallback(
    async (planCode: string): Promise<ChangePlanResult> => {
      if (planChangeRunning.current || switchRunning.current) {
        return { status: 'busy' }
      }

      const before = stateRef.current
      const shownSlug = before.status === 'ready' ? before.tenant.slug : null
      if (shownSlug === null) {
        return { status: 'failed' } // nothing on screen to change the plan of
      }

      planChangeRunning.current = true
      setPlanChangePending(true)
      const startedIn = generation.current
      try {
        // The change is made for the tenant shown now; a gateway whose session has moved on refuses it (409).
        const tenant = parseTenant(await postJson<unknown>('/api/platform/subscription', { planCode }, { tenant: shownSlug }))
        const current = stateRef.current
        if (
          generation.current !== startedIn ||
          current.status !== 'ready' ||
          current.tenant.slug !== shownSlug ||
          tenant.slug !== shownSlug ||
          slugRef.current !== shownSlug
        ) {
          // Not stored: it is not for the tenant the session has (or the session left that tenant and came back, so the
          // data on screen is not the data this change started from). A session that already moved on is loaded by the
          // slug effect; when it has not, ask the session who it is now.
          if (slugRef.current === shownSlug) {
            await sessionApi.reload()
            const fresh = sessionApi.getState()
            if (fresh.status === 'signedIn' && fresh.user.tenant === shownSlug) {
              await load(shownSlug, false)
            }
          }

          return { status: 'tenantChanged' }
        }

        requestId.current++
        setState({ ...current, tenant, denied: {} })
        return { status: 'changed' }
      } catch (error) {
        if (generation.current !== startedIn) {
          // The session left the tenant this change was made for (and may have come back): whatever the answer was, it
          // is not about the tenant on screen. Nothing is written and nothing is reloaded.
          return { status: 'tenantChanged' }
        }

        if (error instanceof SessionExpiredError) {
          return { status: 'sessionExpired' }
        }

        if (error instanceof TenantMismatchError) {
          // Refused before anything ran: no retry, nothing changes here. The session reload shows the new tenant.
          return { status: 'tenantChanged' }
        }

        if (error instanceof ApiError && error.status === 409) {
          // The user asked for this plan, so the refreshed state is a fresh start: a stale denial must not
          // keep the module locked until a page reload.
          const reloadSlug = slugRef.current
          return {
            status: 'conflict',
            reloaded:
              signedIn && reloadSlug !== null && reloadSlug === shownSlug
                ? await load(reloadSlug, stateRef.current.status === 'ready', true)
                : false,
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
    [load, signedIn, sessionApi],
  )

  const switchTenant = useCallback(
    async (tenant: string): Promise<SwitchTenantResult> => {
      if (switchRunning.current || planChangeRunning.current) {
        return { status: 'busy' }
      }

      switchRunning.current = true
      setSwitchPending(true)
      sessionApi.clearNotice() // a user-initiated switch replaces an old "switched in another tab" notice
      try {
        await postJson('/bff/tenant', { tenant })
        // What the shell shows afterwards is what /bff/user returns after the 204: another tab may have switched again.
        // The session's reconcile chain remembers this tab's own target, so it never announces it as another tab's.
        const reconciled = await sessionApi.reloadAfterSwitch(tenant)
        const next = sessionApi.getState()
        // A chain whose last request failed may still have stored the target: the switch is done when the session shows it.
        if (!reconciled && !(next.status === 'signedIn' && next.user.tenant === tenant)) {
          return { status: 'failed' }
        }

        return { status: 'switched', tenant: next.status === 'signedIn' ? next.user.tenant : null }
      } catch (error) {
        if (error instanceof SessionExpiredError) {
          return { status: 'sessionExpired' }
        }

        return error instanceof ApiError && error.status === 403 ? { status: 'forbidden' } : { status: 'failed' }
      } finally {
        switchRunning.current = false
        setSwitchPending(false)
      }
    },
    [sessionApi],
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
    () => ({
      state,
      refresh,
      planChangePending,
      switchPending,
      switchTenant,
      applyDenial,
      retryModule,
      changePlan,
      accessOf,
    }),
    [state, refresh, planChangePending, switchPending, switchTenant, applyDenial, retryModule, changePlan, accessOf],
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
