import { useEffect, useRef } from 'react'
import { AppLink } from './components/AppLink.tsx'
import { AppSwitcher } from './components/AppSwitcher.tsx'
import { ModulePage } from './components/ModulePage.tsx'
import { TenantSwitcher } from './components/TenantSwitcher.tsx'
import { OpenOrderPage } from './pages/OpenOrderPage.tsx'
import { currentPath, navigate, usePath } from './router.ts'
import { isOpenPath, matchOpenOrder, matchRoute } from './routes.ts'
import { loginUrl } from './session/session.ts'
import { useSession, useSessionApi } from './session/SessionProvider.tsx'
import { useTenant } from './tenant/TenantProvider.tsx'

function NotFound() {
  return (
    <section>
      <h1>Page not found</h1>
      <p>
        <AppLink href="/">Back to the dashboard</AppLink>
      </p>
    </section>
  )
}

/**
 * A sub-resource route (`/crm/{id}`) means nothing in another tenant: when the session's tenant changes (this tab's
 * switcher or another tab's switch), the shell goes to the module's root instead of asking the new tenant for the old id.
 */
function useLeaveSubResourceOnTenantChange(slug: string | null) {
  // The last tenant that was selected: a moment without one (null) in between does not make the next tenant "new".
  const lastSelected = useRef(slug)
  useEffect(() => {
    if (slug === null) {
      return
    }

    const before = lastSelected.current
    lastSelected.current = slug
    if (before !== null && before !== slug) {
      const route = matchRoute(currentPath())
      if (route?.customerId !== undefined) {
        navigate(route.module.path)
      }
    }
  }, [slug])
}

function Main() {
  const path = usePath()
  const session = useSession()
  const { state, refresh } = useTenant()
  useLeaveSubResourceOnTenantChange(session.status === 'signedIn' ? session.user.tenant : null)

  // The owner email's deep link works in every session state, with or without a selected tenant.
  if (isOpenPath(path)) {
    const open = matchOpenOrder(path)
    return open ? <OpenOrderPage match={open} /> : <NotFound />
  }

  if (state.status === 'noTenant') {
    return <p>Select a tenant to continue.</p>
  }

  if (state.status === 'error') {
    return (
      <div>
        <p role="alert">{state.message}</p>
        <button type="button" onClick={() => void refresh()}>
          Try again
        </button>
      </div>
    )
  }

  const route = matchRoute(path)
  if (!route) {
    return <NotFound />
  }

  if (state.status === 'loading') {
    return <p role="status">Loading…</p>
  }

  // The page belongs to one tenant: another slug remounts it and drops what the old tenant's page had loaded.
  return (
    <ModulePage
      key={`${state.tenant.slug}:${route.module.id}`}
      module={route.module}
      customerId={route.customerId}
    />
  )
}

export default function App() {
  const session = useSession()
  const sessionApi = useSessionApi()
  const { state } = useTenant()
  const plan = state.status === 'ready' ? state.tenant.plan : null
  const tenantName = state.status === 'ready' ? state.tenant.name : null

  return (
    <div className="shell">
      <header className="shell-bar">
        <span className="shell-name">OneBiz</span>
        {session.status === 'signedIn' && (
          <div className="shell-user">
            <span>{session.user.userName ?? session.user.email ?? session.user.userId}</span>
            <TenantSwitcher />
            <span className="shell-tenant">{tenantName ?? session.user.tenant ?? 'No tenant selected'}</span>
            {plan && <span className="plan-badge">{plan.name}</span>}
            <a href={session.user.logoutUrl}>Sign out</a>
          </div>
        )}
        {session.status === 'signedIn' && session.notice && (
          <p className="shell-notice" role="status">
            {session.notice}{' '}
            <button type="button" onClick={() => sessionApi.clearNotice()}>
              Dismiss
            </button>
          </p>
        )}
      </header>
      <div className="shell-body">
        <AppSwitcher />
        <main className="shell-main">
          {session.status === 'loading' && <p role="status">Loading your session…</p>}
          {session.status === 'anonymous' && (
            <div>
              {session.message && <p role="alert">{session.message}</p>}
              <a href={loginUrl(window.location)}>Sign in</a>
            </div>
          )}
          {session.status === 'signedIn' && <Main />}
        </main>
      </div>
    </div>
  )
}
