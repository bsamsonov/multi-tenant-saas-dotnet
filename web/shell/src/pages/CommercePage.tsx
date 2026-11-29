import { storeAdminUrl } from '../routes.ts'
import { useSession } from '../session/SessionProvider.tsx'
import { useTenant } from '../tenant/TenantProvider.tsx'

export const STORE_ADMIN_ADMIN_ONLY_MESSAGE = 'Only a tenant admin can open the store admin.'

/**
 * The entry to the store admin (Medusa), served by the gateway under the shell's own origin. The links open in a new tab
 * and name the tenant this page shows (`onebiz-tenant`): the gateway answers 409 when the session works in another
 * tenant by then. Which links show is only a hint from `/bff/user`; the gateway decides access.
 */
export function CommercePage() {
  const session = useSession()
  const { state } = useTenant()
  const slug = state.status === 'ready' ? state.tenant.slug : null
  const isTenantAdmin = session.status === 'signedIn' && session.user.isTenantAdmin

  return (
    <section>
      <h1>Commerce</h1>
      {slug === null ? null : isTenantAdmin ? (
        <ul>
          {(
            [
              ['Open the store admin', ''],
              ['Orders', 'orders'],
              ['Products', 'products'],
            ] as const
          ).map(([label, subPath]) => (
            <li key={label}>
              <a href={storeAdminUrl(slug, subPath)} target="_blank" rel="noopener noreferrer">
                {label}
              </a>
            </li>
          ))}
        </ul>
      ) : (
        <p>{STORE_ADMIN_ADMIN_ONLY_MESSAGE}</p>
      )}
    </section>
  )
}
