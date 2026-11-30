// Data checks for the demo catalogs. Run with: npm test (Node 22.18+ runs TypeScript files without a build step).
// The explicit .ts extensions are for Node only; this folder is excluded from the Medusa build in tsconfig.json.
import assert from "node:assert/strict"
import { existsSync } from "node:fs"
import path from "node:path"
import { test } from "node:test"
import { goldenCrust } from "../src/scripts/demo-shops/golden-crust.ts"
import { plumPraline } from "../src/scripts/demo-shops/plum-praline.ts"
import { DEFAULT_DEMO_SHOP, resolveDemoShop } from "../src/scripts/demo-shops/types.ts"

const photos = path.resolve(import.meta.dirname, "../../../src/OneBiz.Website.ShopTheme/wwwroot/demo")
const shops = [goldenCrust, plumPraline]

for (const shop of shops) {
  test(`${shop.name}: handles, SKUs and variant titles are unique`, () => {
    const handles = shop.products.map((p) => p.handle)
    assert.equal(new Set(handles).size, handles.length)
    // The seed builds a SKU from the handle and the variant position.
    const skus = shop.products.flatMap((p) => p.variants.map((_, index) => `${p.handle}-${index + 1}`))
    assert.equal(new Set(skus).size, skus.length)
    for (const p of shop.products) {
      assert.ok(p.variants.length > 0, p.handle)
      const titles = p.variants.map((v) => v.title)
      assert.equal(new Set(titles).size, titles.length, p.handle)
      assert.ok(p.variants.every((v) => v.price > 0), p.handle)
    }
  })

  test(`${shop.name}: every category exists once and every product has a photo`, () => {
    const handles = shop.categories.map((c) => c.handle)
    assert.equal(new Set(handles).size, handles.length)
    for (const p of shop.products) {
      assert.ok(handles.includes(p.category), `${p.handle}: unknown category ${p.category}`)
      const file = path.join(photos, shop.photoFolder, `${p.handle}.jpg`)
      assert.ok(existsSync(file), `${p.handle}: missing photo ${file}`)
    }
  })
}

test("names and photo folders of the catalogs are distinct", () => {
  assert.equal(new Set(shops.map((s) => s.name)).size, shops.length)
  assert.equal(new Set(shops.map((s) => s.photoFolder)).size, shops.length)
})

test("a name picks its catalog, no name picks the default, an unknown name fails with the list", () => {
  assert.equal(resolveDemoShop(shops, "plum-praline"), plumPraline)
  assert.equal(resolveDemoShop(shops, " golden-crust "), goldenCrust)
  assert.equal(resolveDemoShop(shops, undefined).name, DEFAULT_DEMO_SHOP)
  assert.equal(resolveDemoShop(shops, "").name, DEFAULT_DEMO_SHOP)
  assert.throws(() => resolveDemoShop(shops, "nope"), /"nope".*golden-crust, plum-praline/)
})

test("the base seed products keep a one-variant shape in both catalogs", () => {
  for (const handle of ["sourdough-loaf", "butter-croissant", "cinnamon-roll"]) {
    for (const shop of shops) {
      const p = shop.products.find((candidate) => candidate.handle === handle)
      assert.ok(p, `${shop.name} lacks ${handle}`)
      assert.deepEqual(p.variants.map((v) => v.title), ["Regular"])
    }
  }
})
