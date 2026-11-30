import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import path from "node:path"
import { createRequire } from "node:module"
import { after, describe, it } from "node:test"
import { fileURLToPath } from "node:url"
import { checkLock, checkProject, checkStub } from "./check-enterprise-packages.mjs"

const here = path.dirname(fileURLToPath(import.meta.url))
const script = path.join(here, "check-enterprise-packages.mjs")
const appDir = path.join(here, "..")
const realStub = path.join(appDir, "stubs/medusa-enterprise")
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

function goodPackageJson() {
  const spec = "file:stubs/medusa-enterprise"
  return {
    name: "x",
    dependencies: { "@medusajs/medusa": "2.23.1", ...Object.fromEntries(names.map((n) => [n, spec])) },
    overrides: Object.fromEntries(names.map((n) => [n, `$${n}`])),
  }
}

function project({ lock = goodLock(), installed = false, packageJson = goodPackageJson() } = {}) {
  const dir = mkdtempSync(path.join(tmpdir(), "enterprise-check-"))
  dirs.push(dir)
  if (lock !== null) writeFileSync(path.join(dir, "package-lock.json"), typeof lock === "string" ? lock : JSON.stringify(lock))
  if (packageJson !== null) writeFileSync(path.join(dir, "package.json"), JSON.stringify(packageJson))
  mkdirSync(path.join(dir, "stubs"), { recursive: true })
  cpSync(realStub, path.join(dir, "stubs/medusa-enterprise"), { recursive: true })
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

  it("fails when the stub entry is missing", () => {
    const lock = goodLock()
    delete lock.packages["stubs/medusa-enterprise"]
    has(checkLock(lock), "stubs/medusa-enterprise is missing")
  })

  for (const [what, change, text] of [
    ["name", { name: "other" }, "must be named"],
    ["license", { license: "LicenseRef-Medusa-Enterprise" }, "must have license MIT"],
    ["resolved", { resolved: "https://example.com/x.tgz" }, "must not have a resolved"],
    ["dependencies", { dependencies: { "@medusajs/rbac": "2.23.1" } }, "must not have dependencies"],
  ]) {
    it(`fails when the stub lock entry has a tampered ${what}`, () => {
      const lock = goodLock()
      Object.assign(lock.packages["stubs/medusa-enterprise"], change)
      has(checkLock(lock), text)
    })
  }

  it("fails on another entry outside node_modules", () => {
    const lock = goodLock()
    lock.packages["vendor/rbac"] = { name: "@medusajs/rbac", version: "1.0.0", license: "MIT" }
    has(checkLock(lock), "unexpected entry vendor/rbac")
  })

  it("fails on any other link entry", () => {
    const lock = goodLock()
    lock.packages["node_modules/innocent"] = { resolved: "stubs/medusa-enterprise", link: true }
    has(checkLock(lock), "node_modules/innocent is a link")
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

describe("stub directory", () => {
  const stubOf = (dir) => path.join(dir, "stubs/medusa-enterprise")
  const editJson = (file, change) => writeFileSync(file, JSON.stringify(change(JSON.parse(readFileSync(file, "utf8")))))

  it("passes the real stub", () => assert.deepEqual(checkStub(project()), []))
  it("fails when stubs is missing", () => {
    const dir = project()
    rmSync(path.join(dir, "stubs"), { recursive: true })
    has(checkStub(dir), "is missing")
    has(checkProject(dir), "is missing")
  })
  it("fails on an extra file in the stub", () => {
    const dir = project()
    writeFileSync(path.join(stubOf(dir), "extra.js"), "")
    has(checkStub(dir), "exactly index.js and package.json")
  })
  it("fails on a nested directory with a real copy", () => {
    const dir = project()
    pkg(dir, "stubs/medusa-enterprise/real", { name: "@medusajs/rbac" })
    has(checkStub(dir), "exactly index.js and package.json")
  })
  it("fails on node_modules inside the stub", () => {
    const dir = project()
    mkdirSync(path.join(stubOf(dir), "node_modules"))
    has(checkStub(dir), "exactly index.js and package.json")
  })
  it("fails on a second directory in stubs", () => {
    const dir = project()
    mkdirSync(path.join(dir, "stubs/other"))
    has(checkStub(dir), "only medusa-enterprise")
  })
  it("fails on a symlinked stub", () => {
    const dir = project()
    const moved = path.join(dir, "moved")
    cpSync(stubOf(dir), moved, { recursive: true })
    rmSync(stubOf(dir), { recursive: true })
    symlinkSync(moved, stubOf(dir), "dir")
    has(checkStub(dir), "not a symlink")
  })
  it("fails on a symlinked stubs directory", () => {
    const dir = project()
    const moved = path.join(dir, "moved")
    cpSync(path.join(dir, "stubs"), moved, { recursive: true })
    rmSync(path.join(dir, "stubs"), { recursive: true })
    symlinkSync(moved, path.join(dir, "stubs"), "dir")
    has(checkStub(dir), "not a symlink")
  })
  it("fails on a symlinked file in the stub", () => {
    const dir = project()
    const real = path.join(dir, "index-real.js")
    cpSync(path.join(stubOf(dir), "index.js"), real)
    rmSync(path.join(stubOf(dir), "index.js"))
    symlinkSync(real, path.join(stubOf(dir), "index.js"))
    has(checkStub(dir), "regular file")
  })
  it("fails on a changed index.js", () => {
    const dir = project()
    writeFileSync(path.join(stubOf(dir), "index.js"), "module.exports = {}\n")
    has(checkStub(dir), "sha256")
  })
  for (const [what, change, text] of [
    ["a dependency", (j) => ({ ...j, dependencies: { "@medusajs/rbac": "2.23.1" } }), "unexpected key"],
    ["a script", (j) => ({ ...j, scripts: { postinstall: "node x" } }), "unexpected key"],
    ["a bin", (j) => ({ ...j, bin: "index.js" }), "unexpected key"],
    ["a name", (j) => ({ ...j, name: "@medusajs/rbac" }), "name must be"],
    ["a license", (j) => ({ ...j, license: "UNLICENSED" }), "license must be MIT"],
    ["private", (j) => ({ ...j, private: false }), "private: true"],
    ["main", (j) => ({ ...j, main: "other.js" }), "main must be"],
  ]) {
    it(`fails on a changed package.json (${what})`, () => {
      const dir = project()
      editJson(path.join(stubOf(dir), "package.json"), change)
      has(checkStub(dir), text)
    })
  }
  it("fails on an Enterprise license phrase in any case or spacing", () => {
    const dir = project({ installed: true })
    pkg(dir, "node_modules/other", { name: "other" }, { LICENSE: "MEDUSA\n  enterprise   edition license" })
    has(checkProject(dir), "Medusa Enterprise Edition")
  })
  it("fails when a name resolves to a subpath of the stub", () => {
    const dir = project({ installed: true })
    mkdirSync(path.join(stubOf(dir), "sub"))
    rmSync(path.join(dir, "node_modules/@medusajs/rbac"))
    symlinkSync(path.join(stubOf(dir), "sub"), path.join(dir, "node_modules/@medusajs/rbac"), "dir")
    has(checkProject(dir), "not to stubs/medusa-enterprise")
  })
})

describe("package.json", () => {
  it("fails when the overrides are removed", () => {
    const j = goodPackageJson()
    delete j.overrides
    has(checkProject(project({ packageJson: j })), 'overrides["@medusajs/rbac"]')
  })
  it("fails when one override is wrong", () => {
    const j = goodPackageJson()
    j.overrides["@medusajs/audit"] = "2.23.1"
    has(checkProject(project({ packageJson: j })), 'overrides["@medusajs/audit"]')
  })
  it("fails when a dependency spec is changed", () => {
    const j = goodPackageJson()
    j.dependencies["@medusajs/auth-oidc"] = "2.23.1"
    has(checkProject(project({ packageJson: j })), 'dependencies["@medusajs/auth-oidc"]')
  })
  it("fails when a direct dependency is gone", () => {
    const j = goodPackageJson()
    delete j.dependencies["@medusajs/rbac"]
    has(checkProject(project({ packageJson: j })), 'dependencies["@medusajs/rbac"]')
  })
  it("fails when package.json is missing", () => has(checkProject(project({ packageJson: null })), "package.json"))
})

describe("command line", () => {
  const run = (...args) => spawnSync(process.execPath, [script, ...args], { encoding: "utf8" })

  it("exits 0 with one line on a good project", () => {
    const r = run(project({ installed: true }), "--require-installed")
    assert.equal(r.status, 0, r.stderr)
    assert.equal(r.stdout.trim().split("\n").length, 1)
  })

  it("exits 2 on an unknown flag", () => {
    const r = run(project(), "--require-instaled")
    assert.equal(r.status, 2)
    assert.match(r.stderr, /--require-instaled/)
  })

  it("exits 2 on more than one positional argument", () => {
    const r = run(project(), project())
    assert.equal(r.status, 2)
    assert.match(r.stderr, /extra arguments/)
  })

  it("still checks when started through a symlink to the script directory", () => {
    const dir = project({ installed: true })
    pkg(dir, "node_modules/a", { name: "@medusajs/rbac" })
    const linkDir = mkdtempSync(path.join(tmpdir(), "enterprise-link-"))
    dirs.push(linkDir)
    symlinkSync(here, path.join(linkDir, "license-check"), "dir")
    const r = spawnSync(process.execPath, [path.join(linkDir, "license-check/check-enterprise-packages.mjs"), dir], { encoding: "utf8" })
    assert.equal(r.status, 1, r.stdout + r.stderr)
    assert.match(r.stderr, /real copy/)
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
  it("the real stub throws with the message", () => {
    assert.throws(() => createRequire(import.meta.url)(realStub), /Medusa Enterprise packages .* are not part of this build/)
  })

  it("the real project passes without node_modules", () => assert.deepEqual(checkProject(appDir), []))

  it("the real lock file passes", () => {
    const lock = JSON.parse(readFileSync(path.join(here, "..", "package-lock.json"), "utf8"))
    assert.deepEqual(checkLock(lock), [])
  })
})
