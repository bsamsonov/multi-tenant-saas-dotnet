// Fails when a Medusa Enterprise package (proprietary, see docs/oss-license-register.md) could reach the build.
// Plain Node ESM, no dependencies. Usage: node license-check/check-enterprise-packages.mjs [projectDir] [--require-installed]
import { createHash } from "node:crypto"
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
export const STUB_NAME = "@onebiz/medusa-enterprise-stub"
// sha256 of stubs/medusa-enterprise/index.js; change it together with the stub, after reading the stub diff.
export const STUB_INDEX_SHA256 = "04f72e419c648036faa9afae6a82f42cdb7e2a96a6052310806af954d8b31a39"
export const STUB_PACKAGE_KEYS = ["name", "version", "private", "description", "license", "main"]
export const STUB_SPEC = `file:${STUB_DIR}`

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

  const stubEntry = packages[STUB_DIR]
  if (!stubEntry || typeof stubEntry !== "object") {
    violations.push(`lock file: the entry ${STUB_DIR} is missing`)
  } else {
    if (stubEntry.name !== STUB_NAME) violations.push(`lock file: ${STUB_DIR} must be named ${STUB_NAME}, found ${JSON.stringify(stubEntry.name)}`)
    if (stubEntry.license !== "MIT") violations.push(`lock file: ${STUB_DIR} must have license MIT, found ${JSON.stringify(stubEntry.license)}`)
    if (stubEntry.resolved !== undefined) violations.push(`lock file: ${STUB_DIR} must not have a resolved field`)
    for (const k of ["dependencies", "optionalDependencies", "peerDependencies", "bin", "link"]) {
      if (stubEntry[k] !== undefined) violations.push(`lock file: ${STUB_DIR} must not have ${k}`)
    }
  }

  for (const [key, entry] of Object.entries(packages)) {
    if (key === "") continue
    if (key !== STUB_DIR && !key.startsWith(MARKER)) {
      violations.push(`lock file: unexpected entry ${key} (only "", ${STUB_DIR} and node_modules/ paths are allowed)`)
      continue
    }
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

    if (entryObj.link === true && !isTopLevelStubLink) violations.push(`lock file: ${key} is a link (only the three top-level stub links are allowed)`)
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
      const text = readFileSync(path.join(dir, e.name), "utf8").replace(/\s+/g, " ").toLowerCase()
      if (text.includes(ENTERPRISE_LICENSE_PHRASE.toLowerCase())) found.push(e.name)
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
    if (!stubReal || real !== stubReal) {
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

const lstatOrUndefined = (p) => {
  try {
    return lstatSync(p)
  } catch {
    return undefined
  }
}

// The stub is the only thing standing in for the proprietary packages, so it must be exactly the reviewed one.
export function checkStub(projectDir) {
  const violations = []
  const stubsDir = path.join(projectDir, "stubs")
  const stubDir = path.join(projectDir, STUB_DIR)
  const stubsStat = lstatOrUndefined(stubsDir)
  if (!stubsStat) return [`stub: ${stubsDir} is missing`]
  if (stubsStat.isSymbolicLink() || !stubsStat.isDirectory()) return [`stub: ${stubsDir} must be a real directory, not a symlink`]
  const names = readdirSync(stubsDir).sort()
  if (names.length !== 1 || names[0] !== "medusa-enterprise") {
    violations.push(`stub: stubs/ must contain only medusa-enterprise, found ${JSON.stringify(names)}`)
  }
  const stat = lstatOrUndefined(stubDir)
  if (!stat) return [...violations, `stub: ${STUB_DIR} is missing`]
  if (stat.isSymbolicLink() || !stat.isDirectory()) return [...violations, `stub: ${STUB_DIR} must be a real directory, not a symlink`]
  const files = readdirSync(stubDir).sort()
  if (files.length !== 2 || files[0] !== "index.js" || files[1] !== "package.json") {
    violations.push(`stub: ${STUB_DIR} must contain exactly index.js and package.json, found ${JSON.stringify(files)}`)
  }
  const regular = {}
  for (const f of ["index.js", "package.json"]) {
    const st = lstatOrUndefined(path.join(stubDir, f))
    if (!st) violations.push(`stub: ${STUB_DIR}/${f} is missing`)
    else if (!st.isFile()) violations.push(`stub: ${STUB_DIR}/${f} must be a regular file`)
    else regular[f] = true
  }
  if (regular["index.js"]) {
    const hash = createHash("sha256").update(readFileSync(path.join(stubDir, "index.js"))).digest("hex")
    if (hash !== STUB_INDEX_SHA256) violations.push(`stub: ${STUB_DIR}/index.js has sha256 ${hash}, expected ${STUB_INDEX_SHA256}`)
  }
  if (regular["package.json"]) {
    const pkg = readJson(path.join(stubDir, "package.json"))
    if (!pkg || typeof pkg !== "object" || Array.isArray(pkg)) {
      violations.push(`stub: ${STUB_DIR}/package.json is not a JSON object`)
    } else {
      for (const k of Object.keys(pkg)) {
        if (!STUB_PACKAGE_KEYS.includes(k)) violations.push(`stub: ${STUB_DIR}/package.json has an unexpected key ${JSON.stringify(k)}`)
      }
      if (pkg.name !== STUB_NAME) violations.push(`stub: package.json name must be ${STUB_NAME}, found ${JSON.stringify(pkg.name)}`)
      if (pkg.license !== "MIT") violations.push(`stub: package.json license must be MIT, found ${JSON.stringify(pkg.license)}`)
      if (pkg.private !== true) violations.push("stub: package.json must have private: true")
      if (pkg.main !== "index.js") violations.push(`stub: package.json main must be index.js, found ${JSON.stringify(pkg.main)}`)
    }
  }
  return violations
}

// The three names must stay mapped to the stub as direct dependencies and as overrides, or a regenerated lock loses them.
export function checkPackageJson(projectDir) {
  const file = path.join(projectDir, "package.json")
  const pkg = existsSync(file) ? readJson(file) : undefined
  if (!pkg || typeof pkg !== "object") return [`package.json: ${file} not found or not valid JSON`]
  const violations = []
  for (const name of ENTERPRISE_PACKAGES) {
    if (pkg.dependencies?.[name] !== STUB_SPEC) {
      violations.push(`package.json: dependencies["${name}"] must be "${STUB_SPEC}", found ${JSON.stringify(pkg.dependencies?.[name])}`)
    }
    if (pkg.overrides?.[name] !== `$${name}`) {
      violations.push(`package.json: overrides["${name}"] must be "$${name}", found ${JSON.stringify(pkg.overrides?.[name])}`)
    }
  }
  return violations
}

export function checkProject(projectDir, options = {}) {
  const violations = []
  const { lock, violations: lockProblems } = readLock(projectDir)
  if (lockProblems) violations.push(...lockProblems)
  else violations.push(...checkLock(lock))
  violations.push(...checkPackageJson(projectDir))
  violations.push(...checkStub(projectDir))
  violations.push(...checkInstalled(projectDir, options))
  return violations
}

export function main(argv) {
  const flags = argv.filter((a) => a.startsWith("--"))
  const unknown = flags.filter((f) => f !== "--require-installed")
  const args = argv.filter((a) => !a.startsWith("--"))
  if (unknown.length > 0 || args.length > 1) {
    console.error(`Unknown or extra arguments: ${[...unknown, ...args.slice(1)].join(" ")}`)
    console.error("Usage: node license-check/check-enterprise-packages.mjs [projectDir] [--require-installed]")
    return 2
  }
  const requireInstalled = flags.length > 0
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

// Compare real paths: running through a symlinked directory must not skip the check silently.
const isEntryPoint = () => {
  try {
    return Boolean(process.argv[1]) && realpathSync(process.argv[1]) === realpathSync(fileURLToPath(import.meta.url))
  } catch {
    return false
  }
}
if (isEntryPoint()) {
  process.exitCode = main(process.argv.slice(2))
}
