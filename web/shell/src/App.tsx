import { modules } from './modules.ts'

export default function App() {
  return (
    <div className="shell">
      <header className="shell-bar">
        <span className="shell-name">OneBiz</span>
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
          <p>Select a module to get started.</p>
        </main>
      </div>
    </div>
  )
}
