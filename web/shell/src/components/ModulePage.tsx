import { useState } from 'react'
import { ApiError, postJson, SessionExpiredError } from '../api/http.ts'
import type { ModuleInfo } from '../modules.ts'
import { parseTenant } from '../tenant/parsers.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const FORBIDDEN_MESSAGE = 'Only a tenant admin can change the plan.'
export const TOO_MANY_MESSAGE = 'Too many plan changes. Try again in a minute.'
export const UPGRADE_FAILED_MESSAGE = 'Could not change the plan. Try again.'

export function ModulePage({ module }: { module: ModuleInfo }) {
  const { state, accessOf, replaceTenant, refresh } = useTenant()
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState<string | null>(null)
  const access = accessOf(module)

  async function upgrade(planCode: string) {
    setBusy(true)
    setMessage(null)
    try {
      replaceTenant(parseTenant(await postJson<unknown>('/api/platform/subscription', { planCode })))
    } catch (error) {
      if (error instanceof SessionExpiredError) {
        return
      }

      if (error instanceof ApiError && error.status === 409) {
        refresh()
      } else if (error instanceof ApiError && error.status === 403) {
        setMessage(FORBIDDEN_MESSAGE)
      } else if (error instanceof ApiError && error.status === 429) {
        setMessage(TOO_MANY_MESSAGE)
      } else {
        setMessage(UPGRADE_FAILED_MESSAGE)
      }
    } finally {
      setBusy(false)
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
          <button type="button" disabled={busy} onClick={() => void upgrade(upgradeTo.code)}>
            Upgrade to {upgradeTo.name}
          </button>
        </>
      )}
      {message && <p role="alert">{message}</p>}
    </section>
  )
}
