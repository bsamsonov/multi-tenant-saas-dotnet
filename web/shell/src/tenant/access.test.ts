import { describe, expect, it } from 'vitest'
import { moduleAccess } from './access.ts'
import type { Plan } from './types.ts'

const mk = (code: string, sortOrder: number, modules: string[]): Plan => ({
  code,
  name: code[0]!.toUpperCase() + code.slice(1),
  monthlyPrice: 0,
  transactionFeePercent: 0,
  maxUsers: null,
  modules,
  sortOrder,
})

// Deliberately not sorted.
const plans = [
  mk('pro', 30, ['crm', 'commerce', 'inventory', 'website', 'integrations', 'reports']),
  mk('free', 10, ['crm', 'commerce']),
  mk('business', 40, ['crm', 'commerce', 'inventory', 'website', 'integrations', 'reports']),
  mk('growth', 20, ['crm', 'commerce', 'inventory', 'website']),
]

function tenantOn(code: string | null) {
  const p = plans.find((x) => x.code === code)
  return { plan: p ? { code: p.code, name: p.name, since: '', modules: p.modules } : null }
}

describe('moduleAccess', () => {
  it('is open for a module without an entitlement, even without a plan', () => {
    expect(moduleAccess({ entitlement: null }, tenantOn(null), plans)).toEqual({ state: 'open' })
  })

  it('is open when the current plan contains the module', () => {
    expect(moduleAccess({ entitlement: 'crm' }, tenantOn('free'), plans)).toEqual({ state: 'open' })
  })

  it('points to the plan with the lowest sortOrder, whatever the input order', () => {
    expect(moduleAccess({ entitlement: 'website' }, tenantOn('free'), plans)).toEqual({
      state: 'locked',
      upgradeTo: { code: 'growth', name: 'Growth' },
    })
    expect(moduleAccess({ entitlement: 'reports' }, tenantOn('free'), plans)).toEqual({
      state: 'locked',
      upgradeTo: { code: 'pro', name: 'Pro' },
    })
  })

  it('ignores the current plan when choosing upgradeTo', () => {
    // The tenant's plan snapshot lacks "reports" but the catalog entry of the same code has it: still not an upgrade.
    const tenant = { plan: { code: 'free', name: 'Free', since: '', modules: ['crm'] } }
    const catalog = [mk('free', 10, ['crm', 'reports'])]
    expect(moduleAccess({ entitlement: 'reports' }, tenant, catalog)).toEqual({ state: 'locked', upgradeTo: null })
  })

  it('locks gated modules for a tenant without a plan, pointing to the cheapest plan', () => {
    expect(moduleAccess({ entitlement: 'crm' }, tenantOn(null), plans)).toEqual({
      state: 'locked',
      upgradeTo: { code: 'free', name: 'Free' },
    })
  })

  it('has no upgradeTo when no plan contains the module', () => {
    expect(moduleAccess({ entitlement: 'unknown' }, tenantOn('free'), plans)).toEqual({
      state: 'locked',
      upgradeTo: null,
    })
  })
})
