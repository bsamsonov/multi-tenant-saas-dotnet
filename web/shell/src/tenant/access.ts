import type { ModuleInfo } from '../modules.ts'
import type { Plan, Tenant } from './types.ts'

export type ModuleAccess =
  | { readonly state: 'open' }
  | { readonly state: 'locked'; readonly upgradeTo: { readonly code: string; readonly name: string } | null }

/**
 * Whether the tenant's plan includes the module. For a locked module, upgradeTo follows the gateway's rule:
 * the plan with the lowest sortOrder (other than the current one) that contains the module, or null.
 */
export function moduleAccess(
  module: Pick<ModuleInfo, 'entitlement'>,
  tenant: Pick<Tenant, 'plan'>,
  plans: readonly Plan[],
): ModuleAccess {
  const { entitlement } = module
  if (entitlement === null || tenant.plan?.modules.includes(entitlement)) {
    return { state: 'open' }
  }

  let best: Plan | undefined
  for (const plan of plans) {
    if (plan.code === tenant.plan?.code || !plan.modules.includes(entitlement)) {
      continue
    }

    if (best === undefined || plan.sortOrder < best.sortOrder) {
      best = plan
    }
  }

  return { state: 'locked', upgradeTo: best ? { code: best.code, name: best.name } : null }
}
