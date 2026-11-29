import { useState } from 'react'
import type { ModuleInfo } from '../modules.ts'
import { BillingPage } from '../pages/BillingPage.tsx'
import { CommercePage } from '../pages/CommercePage.tsx'
import { CustomerProfilePage } from '../pages/CustomerProfilePage.tsx'
import { CustomersPage } from '../pages/CustomersPage.tsx'
import { DashboardPage } from '../pages/Dashboard.tsx'
import { ReportsPage } from '../pages/ReportsPage.tsx'
import { WebsitePage } from '../pages/WebsitePage.tsx'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const FORBIDDEN_MESSAGE = 'Only a tenant admin can change the plan.'
export const TOO_MANY_MESSAGE = 'Too many plan changes. Try again in a minute.'
export const UPGRADE_FAILED_MESSAGE = 'Could not change the plan. Try again.'
export const RELOAD_FAILED_MESSAGE = 'Could not reload your plan. Try again.'

function OpenModule({ module, customerId }: { module: ModuleInfo; customerId: string | undefined }) {
  switch (module.id) {
    case 'dashboard':
      return <DashboardPage />
    case 'crm':
      return customerId === undefined ? <CustomersPage /> : <CustomerProfilePage key={customerId} customerId={customerId} />
    case 'commerce':
      return <CommercePage />
    case 'website':
      return <WebsitePage />
    case 'reports':
      return <ReportsPage />
    case 'billing':
      return <BillingPage />
  }
}

/** The page of a module: the module's own page when the plan has it, the upgrade prompt when not. */
export function ModulePage({ module, customerId }: { module: ModuleInfo; customerId?: string }) {
  const { state, accessOf, changePlan, planChangePending, switchPending, retryModule } = useTenant()
  const [message, setMessage] = useState<string | null>(null)
  const access = accessOf(module)

  async function upgrade(planCode: string) {
    setMessage(null)
    const result = await changePlan(planCode)
    switch (result.status) {
      case 'forbidden':
        setMessage(FORBIDDEN_MESSAGE)
        break
      case 'tooMany':
        setMessage(TOO_MANY_MESSAGE)
        break
      case 'failed':
        setMessage(UPGRADE_FAILED_MESSAGE)
        break
      case 'conflict':
        if (!result.reloaded) {
          setMessage(RELOAD_FAILED_MESSAGE)
        }
        break
      default:
        break
    }
  }

  if (access.state === 'open') {
    return <OpenModule module={module} customerId={customerId} />
  }

  const currentPlan = state.status === 'ready' ? state.tenant.plan : null
  const { upgradeTo } = access
  // The plan lists the module, so only a refused request locks it: the user may ask the page to load once more.
  const { entitlement } = module
  const lockedByDenial = entitlement !== null && (currentPlan?.modules.includes(entitlement) ?? false)

  return (
    <section>
      <h1>{module.title}</h1>
      {upgradeTo === null ? (
        <p>{module.title} is not available on your plan.</p>
      ) : (
        <>
          <p>
            {module.title} is available on the {upgradeTo.name} plan.{' '}
            {currentPlan ? `Your tenant is on ${currentPlan.name}.` : 'Your tenant has no plan.'}
          </p>
          <button type="button" disabled={planChangePending || switchPending} onClick={() => void upgrade(upgradeTo.code)}>
            Upgrade to {upgradeTo.name}
          </button>
        </>
      )}
      {lockedByDenial && (
        <button type="button" onClick={() => retryModule(entitlement)}>
          Try again
        </button>
      )}
      {message && <p role="alert">{message}</p>}
    </section>
  )
}
