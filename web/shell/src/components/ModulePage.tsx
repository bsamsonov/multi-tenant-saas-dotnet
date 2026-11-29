import { useState } from 'react'
import type { ModuleInfo } from '../modules.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const FORBIDDEN_MESSAGE = 'Only a tenant admin can change the plan.'
export const TOO_MANY_MESSAGE = 'Too many plan changes. Try again in a minute.'
export const UPGRADE_FAILED_MESSAGE = 'Could not change the plan. Try again.'
export const RELOAD_FAILED_MESSAGE = 'Could not reload your plan. Try again.'

export function ModulePage({ module }: { module: ModuleInfo }) {
  const { state, accessOf, changePlan, planChangePending } = useTenant()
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
    return (
      <section>
        <h1>{module.title}</h1>
        <p>This module&apos;s page is not built yet.</p>
      </section>
    )
  }

  const currentPlan = state.status === 'ready' ? state.tenant.plan : null
  const { upgradeTo } = access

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
          <button type="button" disabled={planChangePending} onClick={() => void upgrade(upgradeTo.code)}>
            Upgrade to {upgradeTo.name}
          </button>
        </>
      )}
      {message && <p role="alert">{message}</p>}
    </section>
  )
}
