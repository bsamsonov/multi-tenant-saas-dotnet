export interface TenantPlan {
  readonly code: string
  readonly name: string
  readonly since: string
  readonly modules: readonly string[]
}

/** Where the tenant's public site and its admin are (absolute https URLs from the platform; the shell never builds them). */
export interface TenantWebsite {
  readonly url: string
  readonly adminUrl: string
}

/** What GET /api/platform/tenant (and POST /api/platform/subscription) returns. */
export interface Tenant {
  readonly slug: string
  readonly name: string
  readonly releaseChannel: string
  readonly plan: TenantPlan | null
  readonly commerce: Record<string, unknown> | null
  /** Null when the plan has no website module, or when the payload's value is missing or not usable: "not set up yet". */
  readonly website: TenantWebsite | null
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
