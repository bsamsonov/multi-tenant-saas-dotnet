import type { SwitchTenantResult } from './TenantProvider.tsx'

export const SWITCH_FAILED_MESSAGE = 'Could not switch the tenant.'

/** What a tenant switch says when it did not end in the wanted tenant; null when there is nothing to say. */
export function switchFailureMessage(result: SwitchTenantResult, slug: string): string | null {
  switch (result.status) {
    case 'forbidden':
      return `You are not a member of ${slug}.`
    case 'failed':
      return SWITCH_FAILED_MESSAGE
    default:
      return null // switched, busy (nothing was sent) or an expired session (the session layer owns it)
  }
}
