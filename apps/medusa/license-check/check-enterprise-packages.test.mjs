import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import path from "node:path"
import { after, describe, it } from "node:test"
import { fileURLToPath } from "node:url"
import { checkLock, checkProject } from "./check-enterprise-packages.mjs"

const here = path.dirname(fileURLToPath(import.meta.url))
const script = path.join(here, "check-enterprise-packages.mjs")
const names = ["@medusajs/rbac", "@medusajs/auth-oidc", "@medusajs/audit"]
const dirs = []
after(() => dirs.forEach((d) => rmSync(d, { recursive: true, force: true })))

function goodLock() {
  const packages = {
    "": { name: "x" },
    "node_modules/@medusajs/medusa": { version: "2.23.1", license: "MIT" },
    "node_modules/@medusajs/admin-sdk": { version: "2.23.1" },
    "node_modules/@medusajs/ui/node_modules/cva": { version: "1.0.0", license: "Apache-2.0" },
    "stubs/medusa-enterprise": { name: "@onebiz/medusa-enterprise-stub", version: "1.0.0", license: "MIT" },
  }
  for (const n of names) packages[`node_modules/${n}`] = { resolved: "stubs/medusa-enterprise", link: true }
  return { name: "x", lockfileVersion: 3, packages }
}

function project({ lock = goodLock(), installed = false } = {}) {
  const dir = mkdtempSync(path.join(tmpdir(), "enterprise-check-"))
  dirs.push(dir)
  if (lock !== null) writeFileSync(path.join(dir, "package-lock.json"), typeof lock === "string" ? lock : JSON.stringify(lock))
  mkdirSync(path.join(dir, "stubs/medusa-enterprise"), { recursive: true })
  writeFileSync(path.join(dir, "stubs/medusa-enterprise/package.json"), '{"name":"@onebiz/medusa-enterprise-stub"}')
  if (installed) {
    mkdirSync(path.join(dir, "node_modules/@medusajs"), { recursive: true })
    for (const n of names) symlinkSync(path.join(dir, "stubs/medusa-enterprise"), path.join(dir, "node_modules", n), "dir")
    pkg(dir, "node_modules/@medusajs/medusa", { name: "@medusajs/medusa" })
  }
  return dir
}

function pkg(dir, rel, json, files = {}) {
  mkdirSync(path.join(dir, rel), { recursive: true })
  writeFileSync(path.join(dir, rel, "package.json"), JSON.stringify(json))
  for (const [f, text] of Object.entries(files)) writeFileSync(path.join(dir, rel, f), text)
}

const has = (violations, text) => assert.ok(violations.some((v) => v.includes(text)), `expected "${text}" in ${JSON.stringify(violations)}`)

describe("lock file", () => {
  it("passes the good shape", () => assert.deepEqual(checkLock(goodLock()), []))

  it("fails on a returned tarball entry", () => {
    const lock = goodLock()
    lock.packages["node_modules/@medusajs/rbac"] = {
      version: "2.23.1",
      resolved: "https://registry.npmjs.org/@medusajs/rbac/-/rbac-2.23.1.tgz",
      license: "MIT",
    }
    const v = checkLock(lock)
    has(v, "node_modules/@medusajs/rbac must be")
    has(v, "tarball")
  })

  it("fails on a nested copy", () => {
    const lock = goodLock()
    lock.packages["node_modules/@medusajs/medusa/node_modules/@medusajs/audit"] = { version: "2.23.1", license: "MIT" }
    has(checkLock(lock), "unexpected entry")
  })

  it("fails on an alias", () => {
    const lock = goodLock()
    lock.packages["node_modules/innocent"] = { name: "@medusajs/auth-oidc", version: "1.0.0", license: "MIT" }
    has(checkLock(lock), "alias")
  })

  it("fails when the override and the direct dependency are gone (entry missing)", () => {
    const lock = goodLock()
    delete lock.packages["node_modules/@medusajs/audit"]
    has(checkLock(lock), "node_modules/@medusajs/audit is missing")
  })

  it("fails when an entry is not a link to the stub", () => {
    const lock = goodLock()
    lock.packages["node_modules/@medusajs/rbac"] = { resolved: "stubs/other", link: true }
    has(checkLock(lock), "must be")
  })

  it("fails on a fourth non-MIT @medusajs package", () => {
    const lock = goodLock()
    lock.packages["node_modules/@medusajs/newthing"] = { version: "1.0.0", license: "LicenseRef-Medusa-Enterprise" }
    has(checkLock(lock), "@medusajs/newthing")
  })

  it("fails on a @medusajs package without a license field that is not on the allow list", () => {
    const lock = goodLock()
    lock.packages["node_modules/@medusajs/newthing"] = { version: "1.0.0" }
    has(checkLock(lock), "no license field")
  })

  it("does not flag non-@medusajs packages nested under @medusajs", () => {
    assert.deepEqual(checkLock(goodLock()), [])
  })

  it("fails on an empty lock", () => has(checkLock({ packages: {} }), "no packages"))
})

describe("project", () => {
  it("passes without node_modules", () => assert.deepEqual(checkProject(project()), []))
  it("passes with the stub links installed", () => assert.deepEqual(checkProject(project({ installed: true })), []))

  it("fails on a missing lock file", () => has(checkProject(project({ lock: null })), "not found"))
  it("fails on an empty lock file", () => has(checkProject(project({ lock: "" })), "is empty"))
  it("fails on a corrupt lock file", () => has(checkProject(project({ lock: "{not json" })), "not valid JSON"))

  it("fails when --require-installed finds no node_modules", () => {
    const dir = project()
    assert.deepEqual(checkProject(dir), [])
    has(checkProject(dir, { requireInstalled: true }), "does not exist")
  })

  it("fails on an installed real copy", () => {
    const dir = project()
    pkg(dir, "node_modules/@medusajs/rbac", { name: "@medusajs/rbac" })
    has(checkProject(dir), "real copy of @medusajs/rbac")
  })

  it("fails on a nested installed copy", () => {
    const dir = project({ installed: true })
    pkg(dir, "node_modules/@medusajs/medusa/node_modules/@medusajs/audit", { name: "@medusajs/audit" })
    has(checkProject(dir), "real copy of @medusajs/audit")
  })

  it("fails on a license file that names the Enterprise edition", () => {
    const dir = project({ installed: true })
    pkg(dir, "node_modules/other", { name: "other" }, { "LICENSE.md": "Medusa Enterprise Edition License\n..." })
    has(checkProject(dir), "Medusa Enterprise Edition")
  })

  it("fails when the Enterprise phrase is in the stub", () => {
    const dir = project({ installed: true })
    writeFileSync(path.join(dir, "stubs/medusa-enterprise/LICENSE"), "Medusa Enterprise Edition")
    has(checkProject(dir), "the stub contains")
  })

  it("fails when a name resolves outside the stub", () => {
    const dir = project({ installed: true })
    const elsewhere = path.join(dir, "elsewhere")
    mkdirSync(elsewhere)
    rmSync(path.join(dir, "node_modules/@medusajs/rbac"))
    symlinkSync(elsewhere, path.join(dir, "node_modules/@medusajs/rbac"), "dir")
    has(checkProject(dir), "not to stubs/medusa-enterprise")
  })
})

describe("command line", () => {
  const run = (...args) => spawnSync(process.execPath, [script, ...args], { encoding: "utf8" })

  it("exits 0 with one line on a good project", () => {
    const r = run(project({ installed: true }), "--require-installed")
    assert.equal(r.status, 0, r.stderr)
    assert.equal(r.stdout.trim().split("\n").length, 1)
  })

  it("exits 1 and prints every violation", () => {
    const dir = project({ installed: true })
    pkg(dir, "node_modules/a", { name: "@medusajs/rbac" })
    pkg(dir, "node_modules/b", { name: "@medusajs/audit" })
    const r = run(dir)
    assert.equal(r.status, 1)
    assert.equal(r.stderr.split("\n").filter((l) => l.startsWith("FAIL")).length, 2)
  })
})

describe("repository", () => {
  it("the real lock file passes", () => {
    const lock = JSON.parse(readFileSync(path.join(here, "..", "package-lock.json"), "utf8"))
    assert.deepEqual(checkLock(lock), [])
  })
})
