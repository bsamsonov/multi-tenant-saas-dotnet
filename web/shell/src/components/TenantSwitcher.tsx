import { useId, useState } from 'react'
import { useSession } from '../session/SessionProvider.tsx'
import { switchFailureMessage } from '../tenant/switchMessages.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'

/**
 * The tenant switcher of the top bar, only for a user who belongs to several tenants. A choice posts the switch and
 * shows whatever tenant the session reload returns afterwards. It is disabled while a switch or a plan change runs.
 */
export function TenantSwitcher() {
  const session = useSession()
  const { switchTenant, switchPending, planChangePending } = useTenant()
  const [message, setMessage] = useState<string | null>(null)
  const id = useId()

  if (session.status !== 'signedIn' || session.user.tenants.length < 2) {
    return null
  }

  const current = session.user.tenant

  async function choose(slug: string) {
    if (slug === current) {
      return
    }

    setMessage(null)
    setMessage(switchFailureMessage(await switchTenant(slug), slug))
  }

  return (
    <div className="tenant-switcher">
      <label htmlFor={id}>Tenant</label>
      <select
        id={id}
        value={current ?? ''}
        disabled={switchPending || planChangePending}
        onChange={(event) => void choose(event.target.value)}
      >
        {current === null && (
          <option value="" disabled>
            Select a tenant
          </option>
        )}
        {session.user.tenants.map((slug) => (
          <option key={slug} value={slug}>
            {slug}
          </option>
        ))}
      </select>
      {message && <span role="alert">{message}</span>}
    </div>
  )
}
