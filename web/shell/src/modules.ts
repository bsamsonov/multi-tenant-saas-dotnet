export type ModuleId = 'dashboard' | 'crm' | 'commerce' | 'website' | 'reports' | 'billing'

export interface ModuleInfo {
  readonly id: ModuleId
  readonly title: string
  /** Client route of the module's page. */
  readonly path: string
  /** Plan module code the tenant's plan must contain; null means the module is always open. */
  readonly entitlement: string | null
}

export const modules: readonly ModuleInfo[] = [
  { id: 'dashboard', title: 'Dashboard', path: '/', entitlement: null },
  { id: 'crm', title: 'Customers', path: '/crm', entitlement: 'crm' },
  { id: 'commerce', title: 'Commerce', path: '/commerce', entitlement: 'commerce' },
  { id: 'website', title: 'Website', path: '/website', entitlement: 'website' },
  { id: 'reports', title: 'Reports', path: '/reports', entitlement: 'reports' },
  { id: 'billing', title: 'Billing', path: '/billing', entitlement: null },
]
