import { defineConfig, loadEnv } from "@medusajs/framework/utils"

loadEnv(process.env.NODE_ENV || "development", process.cwd())

/**
 * One Medusa instance per tenant (silo). Everything tenant-specific comes from the environment that the
 * Aspire AppHost sets, so every tenant runs the same image.
 */
module.exports = defineConfig({
  projectConfig: {
    databaseUrl: process.env.DATABASE_URL,
    // The database runs inside the dev container network without TLS.
    databaseDriverOptions: { connection: { ssl: false } },
    http: {
      // Browsers reach the store only through the OneBiz gateway (same origin), so CORS stays closed.
      storeCors: process.env.STORE_CORS ?? "",
      adminCors: process.env.ADMIN_CORS ?? "",
      authCors: process.env.AUTH_CORS ?? "",
      jwtSecret: required("JWT_SECRET"),
      cookieSecret: required("COOKIE_SECRET"),
    },
  },
  admin: {
    // Single sign-on into the admin comes in a later step; until then it is reachable only on the container port.
    disable: process.env.DISABLE_MEDUSA_ADMIN === "true",
    backendUrl: process.env.MEDUSA_BACKEND_URL,
  },
})

function required(name: string): string {
  const value = process.env[name]
  if (!value) {
    throw new Error(`Environment variable ${name} is required`)
  }
  return value
}
