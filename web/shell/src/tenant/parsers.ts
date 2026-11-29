import type { Plan, Tenant, TenantPlan } from './types.ts'

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isStringArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every((v) => typeof v === 'string')
}

function isNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value)
}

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

/** Validates the /api/platform/tenant payload; throws when its shape is not the contract. */
export function parseTenant(value: unknown): Tenant {
  if (!isRecord(value)) {
    throw new Error('Unexpected tenant payload.')
  }

  const { slug, name, releaseChannel, plan, commerce } = value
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
