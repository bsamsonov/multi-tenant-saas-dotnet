import { isNumber, isRecord, isStringArray } from '../api/guards.ts'
import type { Plan, Tenant, TenantPlan, TenantWebsite } from './types.ts'

function parseTenantPlan(value: unknown): TenantPlan {
  if (!isRecord(value)) {
    throw new Error('Unexpected tenant plan payload.')
  }

  const { code, name, since, modules } = value
  if (typeof code !== 'string' || typeof name !== 'string' || typeof since !== 'string' || !isStringArray(modules)) {
    throw new Error('Unexpected tenant plan payload.')
  }

  return { code, name, since, modules }
}

/** An absolute `https:` URL without credentials, as the platform sends it; anything else is not a link the shell follows. */
function isHttpsUrl(value: unknown): value is string {
  if (typeof value !== 'string') {
    return false
  }

  try {
    const url = new URL(value)
    return url.protocol === 'https:' && url.username === '' && url.password === '' && url.hostname !== ''
  } catch {
    return false
  }
}

/** The `website` field: only a pair of absolute https URLs counts; a missing, null or malformed value is "not set up". */
export function parseWebsite(value: unknown): TenantWebsite | null {
  if (!isRecord(value) || !isHttpsUrl(value.url) || !isHttpsUrl(value.adminUrl)) {
    return null
  }

  return { url: value.url, adminUrl: value.adminUrl }
}

/** Validates the /api/platform/tenant payload; throws when its shape is not the contract. */
export function parseTenant(value: unknown): Tenant {
  if (!isRecord(value)) {
    throw new Error('Unexpected tenant payload.')
  }

  const { slug, name, releaseChannel, plan, commerce, website } = value
  if (
    typeof slug !== 'string' ||
    typeof name !== 'string' ||
    typeof releaseChannel !== 'string' ||
    (commerce !== null && commerce !== undefined && !isRecord(commerce))
  ) {
    throw new Error('Unexpected tenant payload.')
  }

  return {
    slug,
    name,
    releaseChannel,
    plan: plan === null || plan === undefined ? null : parseTenantPlan(plan),
    commerce: commerce ?? null,
    website: parseWebsite(website),
  }
}

function parsePlan(value: unknown): Plan {
  if (!isRecord(value)) {
    throw new Error('Unexpected plans payload.')
  }

  const { code, name, monthlyPrice, transactionFeePercent, maxUsers, modules, sortOrder } = value
  if (
    typeof code !== 'string' ||
    typeof name !== 'string' ||
    !isNumber(monthlyPrice) ||
    !isNumber(transactionFeePercent) ||
    (maxUsers !== null && maxUsers !== undefined && !isNumber(maxUsers)) ||
    !isStringArray(modules) ||
    !isNumber(sortOrder)
  ) {
    throw new Error('Unexpected plans payload.')
  }

  return { code, name, monthlyPrice, transactionFeePercent, maxUsers: maxUsers ?? null, modules, sortOrder }
}

/** Validates the /api/platform/plans payload; throws when its shape is not the contract. */
export function parsePlans(value: unknown): Plan[] {
  if (!Array.isArray(value)) {
    throw new Error('Unexpected plans payload.')
  }

  return value.map(parsePlan)
}
