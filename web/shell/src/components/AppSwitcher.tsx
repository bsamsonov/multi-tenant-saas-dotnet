import { modules } from '../modules.ts'
import { usePath } from '../router.ts'
import { matchRoute } from '../routes.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'
import { AppLink } from './AppLink.tsx'

export function AppSwitcher() {
  const active = matchRoute(usePath())?.module.id
  const { state, accessOf } = useTenant()

  return (
    <nav className="shell-nav" aria-label="Modules">
      <ul>
        {modules.map((m) => {
          // Badges only once the plan data is in: no wrong badge before the load finishes.
          const access = state.status === 'ready' ? accessOf(m) : { state: 'open' as const }
          return (
            <li key={m.id}>
              <AppLink href={m.path} aria-current={active === m.id ? 'page' : undefined}>
                {m.title}
              </AppLink>
              {access.state === 'locked' &&
                (access.upgradeTo ? (
                  <span
                    className="plan-badge plan-badge-locked"
                    aria-label={`Available on ${access.upgradeTo.name}`}
                    role="img"
                  >
                    {access.upgradeTo.name}
                  </span>
                ) : (
                  // No plan offers the module: no visible badge, only the label for assistive technology.
                  <span className="visually-hidden" aria-label="Not available on your plan" role="img" />
                ))}
            </li>
          )
        })}
      </ul>
    </nav>
  )
}
