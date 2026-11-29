import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { apiFetch, ApiError, SessionExpiredError, type ModuleNotInPlanError } from '../api/http.ts'
import type { ModuleInfo } from '../modules.ts'
import { useSession } from '../session/SessionProvider.tsx'
import { moduleAccess, type ModuleAccess } from './access.ts'
import { parsePlans, parseTenant } from './parsers.ts'
import type { Plan, Tenant } from './types.ts'

export const TENANT_FAILED_MESSAGE = 'Could not load your workspace data.'

export type TenantState =
  | { readonly status: 'loading' }
  | {
      readonly status: 'ready'
      readonly tenant: Tenant
      readonly plans: readonly Plan[]
      /** Modules the server refused (entitlement -> the plan code it suggested), until the next refresh. */
      readonly denied: Readonly<Record<string, string | null>>
    }
  | { readonly status: 'noTenant' }
  | { readonly status: 'error'; readonly message: string }

export interface TenantContextValue {
  readonly state: TenantState
  /** Reloads the tenant and the plans. In `ready` it happens in the background (the data stays on screen). */
  refresh(): void
  /** A 403 module-not-in-plan from an API: the module is locked at once (the server's upgradeTo wins). */
  applyDenial(error: ModuleNotInPlanError): void
  /** Puts a tenant the server just returned (a plan change) into the store. */
  replaceTenant(tenant: Tenant): void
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

  const load = useCallback(async (background: boolean) => {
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
        setState({ status: 'ready', tenant, plans, denied: {} })
      }
    } catch (error) {
      if (id !== requestId.current || error instanceof SessionExpiredError) {
        return // the session layer owns an expired session
      }

      if (background) {
        return // keep what is on screen
      }

      setState(
        error instanceof ApiError && error.status === 400
          ? { status: 'noTenant' }
          : { status: 'error', message: TENANT_FAILED_MESSAGE },
      )
    }
  }, [])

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

  const refresh = useCallback(() => {
    if (!signedIn || slug === null || slug === undefined) {
      return
    }

    void load(stateRef.current.status === 'ready')
  }, [signedIn, slug, load])

  const applyDenial = useCallback(
    (error: ModuleNotInPlanError) => {
      const current = stateRef.current
      if (current.status === 'ready') {
        setState({ ...current, denied: { ...current.denied, [error.module]: error.upgradeTo } })
      }

      refresh()
    },
    [refresh],
  )

  const replaceTenant = useCallback((tenant: Tenant) => {
    const current = stateRef.current
    if (current.status !== 'ready') {
      return
    }

    requestId.current++
    setState({ ...current, tenant, denied: {} })
  }, [])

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
    () => ({ state, refresh, applyDenial, replaceTenant, accessOf }),
    [state, refresh, applyDenial, replaceTenant, accessOf],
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
