import type { ExecArgs } from "@medusajs/framework/types"
import { ContainerRegistrationKeys, Modules, ProductStatus } from "@medusajs/framework/utils"
import {
  createInventoryLevelsWorkflow,
  createProductCategoriesWorkflow,
  createProductsWorkflow,
  updateProductsWorkflow,
  updateStoresWorkflow,
} from "@medusajs/medusa/core-flows"
import { goldenCrust } from "./demo-shops/golden-crust"
import { plumPraline } from "./demo-shops/plum-praline"
import { resolveDemoShop, type DemoProduct, type DemoShop } from "./demo-shops/types"

/** Store metadata key: the demo catalog is written once, so later edits and deletions by the owner stay. */
const MARKER = "onebiz_demo_shop"

/** Every catalog the script can write; ONEBIZ_DEMO_SHOP picks one by name. */
const SHOPS: DemoShop[] = [goldenCrust, plumPraline]

type Container = ExecArgs["container"]

/**
 * Optional second seed step for a store that should look like a real shop. It runs on every container start, does nothing
 * unless ONEBIZ_DEMO_ASSETS_URL (the public folder of the product photos) is set, and is safe to resume after a failure.
 * ONEBIZ_DEMO_SHOP names the catalog (default golden-crust); an unknown name stops the script before anything is
 * written, unless the store is already seeded.
 */
export default async function seedDemoShop({ container }: ExecArgs) {
  const assetsUrl = process.env.ONEBIZ_DEMO_ASSETS_URL?.replace(/\/+$/, "")
  if (!assetsUrl) {
    return
  }

  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const [store] = await container.resolve(Modules.STORE).listStores()
  if (store.metadata?.[MARKER]) {
    logger.info("The demo shop is already seeded")
    return
  }

  // After the marker check: a wrong name must not keep a store that is already seeded from starting.
  const shop = resolveDemoShop(SHOPS, process.env.ONEBIZ_DEMO_SHOP)
  const photoBase = shop.photoFolder ? `${assetsUrl}/${shop.photoFolder}` : assetsUrl

  const categoryIds = await ensureCategories(container, shop)
  await ensureProducts(container, shop, photoBase, categoryIds, store.default_sales_channel_id)
  await ensureInventoryLevels(container, store.default_location_id)
  await updateStoresWorkflow(container).run({
    input: { selector: { id: store.id }, update: { metadata: { ...store.metadata, [MARKER]: true } } },
  })
  logger.info(`Seeded the demo shop ${shop.name}`)
}

async function ensureCategories(container: Container, shop: DemoShop): Promise<Map<string, string>> {
  const existing = await container
    .resolve(Modules.PRODUCT)
    .listProductCategories({ handle: shop.categories.map((category) => category.handle) })
  const ids = new Map(existing.map((category) => [category.handle, category.id]))
  const missing = shop.categories.filter((category) => !ids.has(category.handle))
  if (missing.length > 0) {
    const { result } = await createProductCategoriesWorkflow(container).run({
      input: { product_categories: missing.map((category) => ({ ...category, is_active: true, is_internal: false })) },
    })
    result.forEach((category) => ids.set(category.handle, category.id))
  }
  return ids
}

async function ensureProducts(
  container: Container,
  shop: DemoShop,
  photoBase: string,
  categoryIds: Map<string, string>,
  salesChannelId: string | null | undefined,
) {
  if (!salesChannelId) {
    throw new Error("The store has no default sales channel")
  }

  const [profile] = await container.resolve(Modules.FULFILLMENT).listShippingProfiles({ type: "default" })
  if (!profile) {
    throw new Error("The store has no default shipping profile")
  }

  const existing = await container
    .resolve(Modules.PRODUCT)
    .listProducts({ handle: shop.products.map((p) => p.handle) }, { take: shop.products.length })
  const existingIds = new Map(existing.map((p) => [p.handle, p.id]))

  const content = (p: DemoProduct) => ({
    title: p.title,
    description: p.description,
    thumbnail: `${photoBase}/${p.handle}.jpg`,
    images: [{ url: `${photoBase}/${p.handle}.jpg` }],
    category_ids: [categoryIds.get(p.category)!],
  })

  for (const p of shop.products.filter((candidate) => existingIds.has(candidate.handle))) {
    await updateProductsWorkflow(container).run({
      input: { selector: { id: existingIds.get(p.handle)! }, update: content(p) },
    })
  }

  const missing = shop.products.filter((p) => !existingIds.has(p.handle))
  if (missing.length === 0) {
    return
  }

  await createProductsWorkflow(container).run({
    input: {
      products: missing.map((p) => ({
        ...content(p),
        handle: p.handle,
        status: ProductStatus.PUBLISHED,
        shipping_profile_id: profile.id,
        options: [{ title: p.option, values: p.variants.map((variant) => variant.title) }],
        variants: p.variants.map((variant, index) => ({
          title: variant.title,
          sku: `${p.handle}-${index + 1}`,
          options: { [p.option]: variant.title },
          prices: [{ amount: variant.price, currency_code: "eur" }],
        })),
        sales_channels: [{ id: salesChannelId }],
      })),
    },
  })
}

async function ensureInventoryLevels(container: Container, locationId: string | null | undefined) {
  if (!locationId) {
    throw new Error("The store has no default stock location")
  }

  const { data: items } = await container
    .resolve(ContainerRegistrationKeys.QUERY)
    .graph({ entity: "inventory_item", fields: ["id"] })
  const itemIds = items.map((item) => item.id)
  if (itemIds.length === 0) {
    return
  }

  const existing = await container
    .resolve(Modules.INVENTORY)
    .listInventoryLevels({ location_id: locationId, inventory_item_id: itemIds }, { take: itemIds.length })
  const stocked = new Set(existing.map((level) => level.inventory_item_id))
  const missing = itemIds.filter((id) => !stocked.has(id))
  if (missing.length > 0) {
    await createInventoryLevelsWorkflow(container).run({
      input: {
        inventory_levels: missing.map((inventory_item_id) => ({
          location_id: locationId,
          stocked_quantity: 500,
          inventory_item_id,
        })),
      },
    })
  }
}
