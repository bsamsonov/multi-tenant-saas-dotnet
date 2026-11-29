import { AppLink } from './components/AppLink.tsx'
import { AppSwitcher } from './components/AppSwitcher.tsx'
import { ModulePage } from './components/ModulePage.tsx'
import { usePath } from './router.ts'
import { matchRoute } from './routes.ts'
import { loginUrl } from './session/session.ts'
import { useSession } from './session/SessionProvider.tsx'
import { useTenant } from './tenant/TenantProvider.tsx'

function Main() {
  const path = usePath()
  const { state, refresh } = useTenant()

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
    return (
      <section>
        <h1>Page not found</h1>
        <p>
          <AppLink href="/">Back to the dashboard</AppLink>
        </p>
      </section>
    )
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
            <span className="shell-tenant">{tenantName ?? session.user.tenant ?? 'No tenant selected'}</span>
            {plan && <span className="plan-badge">{plan.name}</span>}
            <a href={session.user.logoutUrl}>Sign out</a>
          </div>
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
