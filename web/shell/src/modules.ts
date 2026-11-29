export type ModuleId = 'dashboard' | 'crm' | 'commerce' | 'website' | 'billing'

export interface ModuleInfo {
  readonly id: ModuleId
  readonly title: string
}

export const modules: readonly ModuleInfo[] = [
  { id: 'dashboard', title: 'Dashboard' },
  { id: 'crm', title: 'Customers' },
  { id: 'commerce', title: 'Commerce' },
  { id: 'website', title: 'Website' },
  { id: 'billing', title: 'Billing' },
]
