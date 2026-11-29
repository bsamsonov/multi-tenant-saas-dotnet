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

/** The platform's tenant slug rule (3 to 40 characters, lower-case letters, digits and inner hyphens). */
const TENANT_SLUG = /^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])$/
const ORDER_ID = /^[A-Za-z0-9_-]{1,64}$/
const OPEN_ORDER = /^\/open\/([^/]+)\/orders\/([^/]+)$/

/** `/open/...` is the owner email's deep link space: a path in it that is not a valid order link is "Page not found". */
export function isOpenPath(path: string): boolean {
  const normalized = normalizePath(path)
  return normalized === '/open' || normalized.startsWith('/open/')
}

export interface OpenOrderMatch {
  /** The tenant the order belongs to (validated). */
  readonly slug: string
  /** The order id (validated, already decoded). */
  readonly orderId: string
  /** Where the order opens: built only from the validated segments, never from a parameter of the link. */
  readonly target: string
}

/** `/open/{slug}/orders/{orderId}` with both segments validated after decoding; null for anything else. */
export function matchOpenOrder(path: string): OpenOrderMatch | null {
  const match = OPEN_ORDER.exec(normalizePath(path))
  if (!match) {
    return null
  }

  let slug: string
  let orderId: string
  try {
    slug = decodeURIComponent(match[1]!)
    orderId = decodeURIComponent(match[2]!)
  } catch {
    return null // a malformed escape such as "%E0%A4%A"
  }

  if (!TENANT_SLUG.test(slug) || !ORDER_ID.test(orderId)) {
    return null
  }

  return { slug, orderId, target: `/apps/commerce/app/orders/${encodeURIComponent(orderId)}` }
}
