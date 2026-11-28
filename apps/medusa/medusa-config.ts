import path from "node:path"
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
  modules: [
    {
      resolve: "@medusajs/medusa/file",
      options: {
        providers: [
          {
            resolve: "@medusajs/medusa/file-local",
            id: "local",
            options: {
              // The directory the store itself serves under /static (a volume in the dev stand, writable by the node user).
              upload_dir: path.join(process.cwd(), "static"),
              // Public file URLs go through the gateway (GET /apps/commerce/static/**), not the container's own port.
              backend_url: process.env.MEDUSA_BACKEND_URL ? `${process.env.MEDUSA_BACKEND_URL}/static` : undefined,
            },
          },
        ],
      },
    },
  ],
  admin: {
    disable: process.env.DISABLE_MEDUSA_ADMIN === "true",
    // The public path behind the gateway: the SPA is served and referenced (assets) under the same path, unchanged.
    path: "/apps/commerce/app",
    // Absolute public URL of the API as the browser sees it (the gateway); baked into the SPA at build time.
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
