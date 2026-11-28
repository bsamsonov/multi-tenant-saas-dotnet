import { timingSafeEqual } from "node:crypto"
import type { MedusaRequest, MedusaResponse } from "@medusajs/framework/http"
import type { MedusaContainer } from "@medusajs/framework/types"
import { ContainerRegistrationKeys, generateJwtToken, Modules } from "@medusajs/framework/utils"
import { createUserAccountWorkflow } from "@medusajs/medusa/core-flows"

/**
 * Server-to-server single sign-on for the store admin. The OneBiz gateway has already decided that the caller is a
 * tenant admin of this store; this route only turns that decision into a short-lived Medusa admin token and creates
 * the matching Medusa user just in time. It is unreachable from browsers (the gateway never forwards it) and
 * is protected by a per-store shared secret, so the Medusa user and its token are minted for the gateway only.
 */
export const AUTHENTICATE = false

/** Provider id of the auth identities created here; the Keycloak subject is the provider entity id. */
const PROVIDER = "onebiz-gateway"
const SECRET_HEADER = "x-onebiz-sso-secret"
const TOKEN_TTL_SECONDS = 15 * 60
const RACE_RETRIES = 5
const RACE_RETRY_DELAY_MS = 100

type SsoBody = {
  subject: string
  email: string
  email_verified: boolean
  first_name?: string
  last_name?: string
}

type Outcome = "created" | "linked" | "existing"

export async function POST(req: MedusaRequest, res: MedusaResponse) {
  const expected = process.env.ONEBIZ_SSO_SECRET
  if (!expected) {
    return res.status(503).json({ message: "Single sign-on is not configured" })
  }
  if (!secretMatches(req.headers[SECRET_HEADER], expected)) {
    return res.status(401).json({ message: "Unauthorized" })
  }

  const body = parseBody(req.body)
  if (!body) {
    return res.status(400).json({ message: "Invalid single sign-on request" })
  }

  const container = req.scope
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const resolved = await resolveUser(container, body)
  if (resolved === "unverified") {
    return res.status(403).json({ message: "Email address is not verified" })
  }

  const { userId, authIdentityId, outcome } = resolved
  logger.info(`Admin single sign-on: ${outcome} user ${userId}`)

  const { http } = container.resolve(ContainerRegistrationKeys.CONFIG_MODULE).projectConfig
  // The same payload shape Medusa signs for its own admin logins, so the standard authentication middleware accepts it.
  const token = generateJwtToken(
    {
      actor_id: userId,
      actor_type: "user",
      auth_identity_id: authIdentityId,
      app_metadata: { user_id: userId },
      user_metadata: {},
    },
    { secret: http.jwtSecret as string, expiresIn: TOKEN_TTL_SECONDS },
  )

  return res.status(200).json({ token, expires_in: TOKEN_TTL_SECONDS, user_id: userId })
}

function secretMatches(header: string | string[] | undefined, expected: string): boolean {
  if (typeof header !== "string") {
    return false
  }
  const given = Buffer.from(header)
  const wanted = Buffer.from(expected)
  // timingSafeEqual throws on different lengths; the length itself is not a secret worth hiding here.
  return given.length === wanted.length && timingSafeEqual(given, wanted)
}

function parseBody(raw: unknown): SsoBody | null {
  if (typeof raw !== "object" || raw === null) {
    return null
  }
  const body = raw as Record<string, unknown>
  const { subject, email, email_verified: verified, first_name: first, last_name: last } = body
  if (typeof subject !== "string" || subject.length === 0 || subject.length > 255) {
    return null
  }
  if (typeof email !== "string" || email.length === 0 || email.length > 320 || !email.includes("@")) {
    return null
  }
  if (typeof verified !== "boolean") {
    return null
  }
  if ((first != null && typeof first !== "string") || (last != null && typeof last !== "string")) {
    return null
  }
  return {
    subject,
    email: email.trim().toLowerCase(),
    email_verified: verified,
    first_name: first || undefined,
    last_name: last || undefined,
  }
}

type Resolved = { userId: string; authIdentityId: string; outcome: Outcome }

/**
 * Parallel first requests of one subject (the gateway fans out the SPA's calls) share one resolution inside this process:
 * a store runs as one container per tenant, so this removes the race for the gateway's own parallel calls.
 */
const inflight = new Map<string, Promise<Resolved | "unverified">>()

function resolveUser(container: MedusaContainer, body: SsoBody): Promise<Resolved | "unverified"> {
  const running = inflight.get(body.subject)
  if (running) {
    return running
  }
  const started = resolveUserOnce(container, body).finally(() => inflight.delete(body.subject))
  inflight.set(body.subject, started)
  return started
}

async function resolveUserOnce(container: MedusaContainer, body: SsoBody): Promise<Resolved | "unverified"> {
  let found = await findByProviderIdentity(container, body.subject)
  if (found?.userId && !(await userExists(container, found.userId))) {
    // The user was deleted in the admin: the identity points to nobody and would fail for ever. Drop it, so the subject
    // is resolved like a new one (linked by verified email or created).
    await container.resolve(Modules.AUTH).deleteAuthIdentities([found.authIdentityId])
    found = null
  }
  if (found?.userId) {
    await refreshName(container, found.userId, body)
    return { userId: found.userId, authIdentityId: found.authIdentityId, outcome: "existing" }
  }

  // A new subject is trusted to own the email address only when the identity provider verified it.
  if (!body.email_verified) {
    return "unverified"
  }

  try {
    return await createOrLink(container, body, found?.authIdentityId)
  } catch (error) {
    // Several gateway instances (or processes) may race on the unique provider identity: the loser waits for the
    // winner to finish linking its user.
    for (let attempt = 0; attempt < RACE_RETRIES; attempt++) {
      const winner = await findByProviderIdentity(container, body.subject)
      if (winner?.userId) {
        return { userId: winner.userId, authIdentityId: winner.authIdentityId, outcome: "existing" }
      }
      await new Promise((resolve) => setTimeout(resolve, RACE_RETRY_DELAY_MS))
    }
    throw error
  }
}

async function userExists(container: MedusaContainer, userId: string): Promise<boolean> {
  const [user] = await container.resolve(Modules.USER).listUsers({ id: userId }, { take: 1 })
  return Boolean(user)
}

async function findByProviderIdentity(container: MedusaContainer, subject: string) {
  const auth = container.resolve(Modules.AUTH)
  const [identity] = await auth.listAuthIdentities(
    { provider_identities: { provider: PROVIDER, entity_id: subject } },
    { relations: ["provider_identities"], take: 1 },
  )
  if (!identity) {
    return null
  }
  const userId = identity.app_metadata?.user_id
  return { userId: typeof userId === "string" ? userId : undefined, authIdentityId: identity.id }
}

/** `orphanId` is an auth identity left without a user by an interrupted earlier attempt; it is completed, not duplicated. */
async function createOrLink(container: MedusaContainer, body: SsoBody, orphanId?: string): Promise<Resolved> {
  const auth = container.resolve(Modules.AUTH)
  const users = container.resolve(Modules.USER)

  const authIdentity = orphanId
    ? { id: orphanId }
    : await auth.createAuthIdentities({
        provider_identities: [{ provider: PROVIDER, entity_id: body.subject, user_metadata: { email: body.email } }],
      })

  // Keycloak re-imports the realm on every start of the dev stand, so the subject of the same person changes:
  // the existing Medusa user (found by email) is linked to the new identity instead of creating a duplicate.
  const [user] = await users.listUsers({ email: body.email }, { take: 1 })
  if (user) {
    await auth.updateAuthIdentities({ id: authIdentity.id, app_metadata: { user_id: user.id } })
    await refreshName(container, user.id, body)
    return { userId: user.id, authIdentityId: authIdentity.id, outcome: "linked" }
  }

  const { result } = await createUserAccountWorkflow(container).run({
    input: {
      authIdentityId: authIdentity.id,
      userData: { email: body.email, first_name: body.first_name, last_name: body.last_name },
    },
  })
  return { userId: result.id, authIdentityId: authIdentity.id, outcome: "created" }
}

async function refreshName(container: MedusaContainer, userId: string, body: SsoBody) {
  if (!body.first_name && !body.last_name) {
    return
  }
  const users = container.resolve(Modules.USER)
  const user = await users.retrieveUser(userId)
  if (user.first_name !== (body.first_name ?? user.first_name) || user.last_name !== (body.last_name ?? user.last_name)) {
    await users.updateUsers({
      id: userId,
      first_name: body.first_name ?? user.first_name,
      last_name: body.last_name ?? user.last_name,
    })
  }
}
