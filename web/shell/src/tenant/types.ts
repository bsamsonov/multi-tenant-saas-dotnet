export interface TenantPlan {
  readonly code: string
  readonly name: string
  readonly since: string
  readonly modules: readonly string[]
}

/** What GET /api/platform/tenant (and POST /api/platform/subscription) returns. */
export interface Tenant {
  readonly slug: string
  readonly name: string
  readonly releaseChannel: string
  readonly plan: TenantPlan | null
  readonly commerce: Record<string, unknown> | null
}

/** One item of GET /api/platform/plans. */
export interface Plan {
  readonly code: string
  readonly name: string
  readonly monthlyPrice: number
  readonly transactionFeePercent: number
  readonly maxUsers: number | null
  readonly modules: readonly string[]
  readonly sortOrder: number
}
