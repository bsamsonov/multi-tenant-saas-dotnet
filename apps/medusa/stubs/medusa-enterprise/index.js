// Stands in for @medusajs/rbac, @medusajs/auth-oidc and @medusajs/audit (proprietary, see docs/oss-license-register.md).
// Medusa imports them only when their feature is licensed and configured, so reaching this line is a configuration error.
throw new Error("Medusa Enterprise packages (rbac, auth-oidc, audit) are not part of this build")
