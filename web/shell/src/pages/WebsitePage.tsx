import { useSession } from '../session/SessionProvider.tsx'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const SITE_NOT_SET_UP_MESSAGE = 'The site is not set up yet.'
export const SITE_ADMIN_ADMIN_ONLY_MESSAGE = 'Only a tenant admin can open the site admin.'

/**
 * The entry to the tenant's site and the site admin. Both live on the site's own origin (another site than the shell), so
 * they open in a new tab and have their own sign-in. The URLs come from the platform; the shell builds none.
 */
export function WebsitePage() {
  const session = useSession()
  const { state } = useTenant()
  const website = state.status === 'ready' ? state.tenant.website : null
  const loaded = state.status === 'ready'
  const isTenantAdmin = session.status === 'signedIn' && session.user.isTenantAdmin

  return (
    <section>
      <h1>Website</h1>
      {!loaded ? null : website === null ? (
        <p>{SITE_NOT_SET_UP_MESSAGE}</p>
      ) : (
        <ul>
          <li>
            <a href={website.url} target="_blank" rel="noopener noreferrer">
              Open the site
            </a>
          </li>
          <li>
            {isTenantAdmin ? (
              <a href={website.adminUrl} target="_blank" rel="noopener noreferrer">
                Open the site admin
              </a>
            ) : (
              SITE_ADMIN_ADMIN_ONLY_MESSAGE
            )}
          </li>
        </ul>
      )}
    </section>
  )
}
