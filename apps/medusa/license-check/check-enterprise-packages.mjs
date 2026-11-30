// Fails when a Medusa Enterprise package (proprietary, see docs/oss-license-register.md) could reach the build.
// Plain Node ESM, no dependencies. Usage: node license-check/check-enterprise-packages.mjs [projectDir] [--require-installed]
import { existsSync, lstatSync, readdirSync, readFileSync, realpathSync } from "node:fs"
import path from "node:path"
import { fileURLToPath } from "node:url"

export const ENTERPRISE_PACKAGES = ["@medusajs/rbac", "@medusajs/auth-oidc", "@medusajs/audit"]
export const STUB_DIR = "stubs/medusa-enterprise"
// No license field in the lock; MIT by the repository LICENSE.
export const NO_LICENSE_ALLOWED = [
  "@medusajs/admin-bundler",
  "@medusajs/admin-sdk",
  "@medusajs/admin-shared",
  "@medusajs/admin-vite-plugin",
]
export const ENTERPRISE_LICENSE_PHRASE = "Medusa Enterprise Edition"

const MARKER = "node_modules/"

// Package name from a lock key: the part after the last "node_modules/", or "" for workspace/link paths.
export function nameFromLockKey(key) {
  const i = key.lastIndexOf(MARKER)
  return i < 0 ? "" : key.slice(i + MARKER.length)
}

export function checkLock(lock) {
  const violations = []
  const packages = lock && typeof lock === "object" ? lock.packages : undefined
  if (!packages || typeof packages !== "object" || Object.keys(packages).length === 0) {
    return ["lock file: no packages (missing, empty or not a lockfile v2/v3)"]
  }
  const names = new Set(ENTERPRISE_PACKAGES)
  const stubTargets = new Set([STUB_DIR])

  for (const name of ENTERPRISE_PACKAGES) {
    const entry = packages[`node_modules/${name}`]
    if (!entry) violations.push(`lock file: node_modules/${name} is missing (must be a link to ${STUB_DIR})`)
    else if (entry.link !== true || entry.resolved !== STUB_DIR) {
      violations.push(`lock file: node_modules/${name} must be {link: true, resolved: "${STUB_DIR}"}, found ${JSON.stringify(entry)}`)
    }
  }

  for (const [key, entry] of Object.entries(packages)) {
    if (key === "") continue
    const entryObj = entry && typeof entry === "object" ? entry : {}
    const keyName = nameFromLockKey(key)
    const isTopLevelStubLink = ENTERPRISE_PACKAGES.some((n) => key === `node_modules/${n}`)
    const isStubItself = stubTargets.has(key)

    if (names.has(keyName) && !isTopLevelStubLink) {
      violations.push(`lock file: unexpected entry ${key} (only top-level links to the stub are allowed)`)
    }
    if (entryObj.name && names.has(entryObj.name) && !isStubItself) {
      violations.push(`lock file: ${key} is an alias for ${entryObj.name}`)
    }
    if (typeof entryObj.resolved === "string" && !(isTopLevelStubLink && entryObj.link === true && entryObj.resolved === STUB_DIR)) {
      for (const n of names) {
        // Registry tarball URLs look like https://registry.npmjs.org/@medusajs/rbac/-/rbac-2.0.0.tgz
        if (entryObj.resolved.includes(`${n}/-/`) || entryObj.resolved.includes(`${n}@`)) {
          violations.push(`lock file: ${key} resolves to the tarball of ${n}: ${entryObj.resolved}`)
        }
      }
    }

    if (isTopLevelStubLink || isStubItself || entryObj.link === true) continue
    const pkgName = entryObj.name ?? keyName
    if (pkgName.startsWith("@medusajs/")) {
      if (entryObj.license === undefined) {
        if (!NO_LICENSE_ALLOWED.includes(pkgName)) {
          violations.push(`lock file: ${key} has no license field (allowed only for ${NO_LICENSE_ALLOWED.join(", ")})`)
        }
      } else if (entryObj.license !== "MIT") {
        violations.push(`lock file: ${key} has license ${JSON.stringify(entryObj.license)}, expected MIT`)
      }
    }
  }
  return violations
}

export function readLock(projectDir) {
  const file = path.join(projectDir, "package-lock.json")
  if (!existsSync(file)) return { violations: [`lock file: ${file} not found`] }
  let text
  try {
    text = readFileSync(file, "utf8")
  } catch (e) {
    return { violations: [`lock file: cannot read ${file}: ${e.message}`] }
  }
  if (text.trim() === "") return { violations: [`lock file: ${file} is empty`] }
  try {
    return { lock: JSON.parse(text) }
  } catch (e) {
    return { violations: [`lock file: ${file} is not valid JSON: ${e.message}`] }
  }
}

function readJson(file) {
  try {
    return JSON.parse(readFileSync(file, "utf8"))
  } catch {
    return undefined
  }
}

function licenseFileHasPhrase(dir, entries) {
  const found = []
  for (const e of entries) {
    if (!e.isFile() || !/^(licen[sc]e|licen[sc]ing)/i.test(e.name)) continue
    try {
      if (readFileSync(path.join(dir, e.name), "utf8").includes(ENTERPRISE_LICENSE_PHRASE)) found.push(e.name)
    } catch {
      // unreadable file: ignore
    }
  }
  return found
}

// Walks node_modules without following symlinks; a package directory is any directory with a package.json.
export function checkInstalled(projectDir, { requireInstalled = false } = {}) {
  const violations = []
  const root = path.join(projectDir, "node_modules")
  if (!existsSync(root)) {
    if (requireInstalled) violations.push(`installed tree: ${root} does not exist (--require-installed)`)
    return violations
  }
  const stubReal = existsSync(path.join(projectDir, STUB_DIR)) ? realpathSync(path.join(projectDir, STUB_DIR)) : undefined

  if (stubReal) {
    for (const f of licenseFileHasPhrase(stubReal, readdirSync(stubReal, { withFileTypes: true }))) {
      violations.push(`installed tree: the stub contains "${ENTERPRISE_LICENSE_PHRASE}" in ${f}`)
    }
  }

  for (const name of ENTERPRISE_PACKAGES) {
    const p = path.join(root, name)
    let real
    try {
      real = realpathSync(p)
    } catch {
      violations.push(`installed tree: ${name} is not installed (it must resolve to the stub)`)
      continue
    }
    if (!stubReal || (real !== stubReal && !real.startsWith(stubReal + path.sep))) {
      violations.push(`installed tree: ${name} resolves to ${real}, not to ${STUB_DIR}`)
    }
  }

  const walk = (dir) => {
    let entries
    try {
      entries = readdirSync(dir, { withFileTypes: true })
    } catch {
      return
    }
    const hasPkg = entries.some((e) => e.name === "package.json" && e.isFile())
    if (hasPkg && dir !== root) {
      const pkg = readJson(path.join(dir, "package.json"))
      if (pkg && ENTERPRISE_PACKAGES.includes(pkg.name)) {
        violations.push(`installed tree: ${dir} is a real copy of ${pkg.name}`)
      }
      for (const f of licenseFileHasPhrase(dir, entries)) {
        violations.push(`installed tree: ${path.join(dir, f)} contains "${ENTERPRISE_LICENSE_PHRASE}"`)
      }
    }
    for (const e of entries) {
      // Symlinks (workspace links, .bin, the stub links) are not followed.
      if (!e.isDirectory() || e.isSymbolicLink()) continue
      if (e.name === ".bin" || e.name === ".cache") continue
      walk(path.join(dir, e.name))
    }
  }
  walk(root)
  return violations
}

export function checkProject(projectDir, options = {}) {
  const violations = []
  const { lock, violations: lockProblems } = readLock(projectDir)
  if (lockProblems) violations.push(...lockProblems)
  else violations.push(...checkLock(lock))
  violations.push(...checkInstalled(projectDir, options))
  return violations
}

export function main(argv) {
  const args = argv.filter((a) => !a.startsWith("--"))
  const requireInstalled = argv.includes("--require-installed")
  const projectDir = path.resolve(args[0] ?? path.join(path.dirname(fileURLToPath(import.meta.url)), ".."))
  const violations = checkProject(projectDir, { requireInstalled })
  if (violations.length > 0) {
    for (const v of violations) console.error(`FAIL ${v}`)
    console.error(`${violations.length} violation(s): Medusa Enterprise packages must stay out of the build`)
    return 1
  }
  console.log(`OK no Medusa Enterprise packages in ${projectDir}${requireInstalled ? " (installed tree checked)" : ""}`)
  return 0
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = main(process.argv.slice(2))
}
