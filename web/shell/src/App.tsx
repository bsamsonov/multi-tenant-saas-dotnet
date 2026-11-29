import { modules } from './modules.ts'
import { loginUrl } from './session/session.ts'
import { useSession } from './session/SessionProvider.tsx'

export default function App() {
  const session = useSession()

  return (
    <div className="shell">
      <header className="shell-bar">
        <span className="shell-name">OneBiz</span>
        {session.status === 'signedIn' && (
          <div className="shell-user">
            <span>{session.user.userName ?? session.user.email ?? session.user.userId}</span>
            <span className="shell-tenant">{session.user.tenant ?? 'No tenant selected'}</span>
            <a href={session.user.logoutUrl}>Sign out</a>
          </div>
        )}
      </header>
      <div className="shell-body">
        <nav className="shell-nav" aria-label="Modules">
          <ul>
            {modules.map((m) => (
              <li key={m.id}>{m.title}</li>
            ))}
          </ul>
        </nav>
        <main className="shell-main">
          {session.status === 'loading' && <p role="status">Loading your session…</p>}
          {session.status === 'anonymous' && (
            <div>
              {session.message && <p role="alert">{session.message}</p>}
              <a href={loginUrl(window.location)}>Sign in</a>
            </div>
          )}
          {session.status === 'signedIn' && <p>Select a module to get started.</p>}
        </main>
      </div>
    </div>
  )
}
