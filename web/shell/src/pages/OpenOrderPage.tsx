import { useCallback, useEffect, useRef, useState } from 'react'
import { AppLink } from '../components/AppLink.tsx'
import type { OpenOrderMatch } from '../routes.ts'
import { loginUrl } from '../session/session.ts'
import { useSession, useSessionApi } from '../session/SessionProvider.tsx'
import { switchFailureMessage } from '../tenant/switchMessages.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const TENANT_CHANGED_ELSEWHERE_MESSAGE = 'The tenant changed in another tab.'

/**
 * The owner email's deep link, `/open/{slug}/orders/{orderId}`. It opens the order in the commerce admin when the session
 * already works in the order's tenant. When it works in another tenant of the user, it asks first: a switch changes what
 * every tab of the browser sees, and a foreign page can send the user to this route, so nothing is switched without a
 * click. It navigates to the admin only when the session shows the order's tenant, never because a request was sent.
 */
export function OpenOrderPage({ match }: { match: OpenOrderMatch }) {
  const session = useSession()
  const sessionApi = useSessionApi()
  const { switchTenant, switchPending, planChangePending } = useTenant()
  const [message, setMessage] = useState<string | null>(null)
  const navigated = useRef(false)
  // True while the click's own switch runs: the click then opens the order itself, after checking the tenant its reload returned.
  const [switching, setSwitching] = useState(false)
  const { slug, orderId, target } = match
  // The order route this page shows while it is mounted; null once the user left. A switch that ends later may only open
  // the order for the route that started it.
  const routeKey = `${slug}/${orderId}`
  const liveRoute = useRef<string | null>(null)
  useEffect(() => {
    liveRoute.current = routeKey
    return () => {
      liveRoute.current = null
    }
  }, [routeKey])
  const user = session.status === 'signedIn' ? session.user : null
  const current = user?.tenant ?? null
  const inCurrentTenant = current === slug

  // Once only. The automatic open replaces this page in the history: Back must not land on /open/... and open the admin again.
  // The open after the click is a plain navigation (the user chose it, and Back returns to the confirmation).
  const open = useCallback(
    (how: 'replace' | 'navigate') => {
      if (!navigated.current) {
        navigated.current = true
        if (how === 'replace') {
          sessionApi.replace(target)
        } else {
          sessionApi.navigate(target)
        }
      }
    },
    [sessionApi, target],
  )

  useEffect(() => {
    if (inCurrentTenant && !switching) {
      open('replace')
    }
  }, [inCurrentTenant, switching, open])

  async function switchAndOpen() {
    setMessage(null)
    const startedOn = routeKey
    setSwitching(true)
    try {
      const result = await switchTenant(slug)
      if (liveRoute.current !== startedOn) {
        return // the user left this page (or moved to another order) while the switch ran: no redirect, no message
      }

      if (result.status === 'switched') {
        // Another tab may have switched again meanwhile: only the tenant the reload returned decides.
        if (result.tenant === slug) {
          open('navigate')
        } else {
          setMessage(TENANT_CHANGED_ELSEWHERE_MESSAGE)
        }

        return
      }

      setMessage(switchFailureMessage(result, slug))
    } finally {
      setSwitching(false)
    }
  }

  if (user === null) {
    return null // the session layer shows the sign-in link (its return URL is this path)
  }

  if (inCurrentTenant) {
    return (
      <section>
        <h1>Open order</h1>
        <p role="status">{`Opening order ${orderId} in ${slug}…`}</p>
      </section>
    )
  }

  if (!user.tenants.includes(slug)) {
    return (
      <section>
        <h1>Open order</h1>
        <p role="alert">{`You do not have access to ${slug}.`}</p>
        <p>
          {/* A tenant joined after login appears only in a new login. */}
          <a href={loginUrl(window.location)}>Sign in again</a>
        </p>
        <p>
          <AppLink href="/">Back to the dashboard</AppLink>
        </p>
      </section>
    )
  }

  return (
    <section>
      <h1>Open order</h1>
      <p>
        {current === null
          ? `This order belongs to ${slug}. No tenant is selected.`
          : `This order belongs to ${slug}. You are working in ${current}.`}
      </p>
      <p>
        <button type="button" disabled={switchPending || planChangePending} onClick={() => void switchAndOpen()}>
          {`Switch to ${slug} and open the order`}
        </button>{' '}
        <AppLink href="/">{current === null ? 'Back to the dashboard' : `Stay in ${current}`}</AppLink>
      </p>
      {message && <p role="alert">{message}</p>}
    </section>
  )
}
