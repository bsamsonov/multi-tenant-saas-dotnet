import { modules, type ModuleInfo } from './modules.ts'
import { normalizePath } from './router.ts'

export interface RouteMatch {
  readonly module: ModuleInfo
  /** Set for the customer profile, `/crm/{customerId}` (already decoded). */
  readonly customerId?: string
}

const CUSTOMER_PROFILE = /^\/crm\/([^/]+)$/

/** The client route of a path: a module page, or the customer profile. Null means "Page not found". */
export function matchRoute(path: string): RouteMatch | null {
  const normalized = normalizePath(path)
  const exact = modules.find((m) => m.path === normalized)
  if (exact) {
    return { module: exact }
  }

  const profile = CUSTOMER_PROFILE.exec(normalized)
  const crm = modules.find((m) => m.id === 'crm')
  if (!profile || !crm) {
    return null
  }

  try {
    const customerId = decodeURIComponent(profile[1]!)
    return customerId === '' ? null : { module: crm, customerId }
  } catch {
    return null // a malformed escape such as "%E0%A4%A"
  }
}
