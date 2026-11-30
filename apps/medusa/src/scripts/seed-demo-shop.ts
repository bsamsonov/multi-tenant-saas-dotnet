import type { ExecArgs } from "@medusajs/framework/types"
import { ContainerRegistrationKeys, Modules, ProductStatus } from "@medusajs/framework/utils"
import {
  createInventoryLevelsWorkflow,
  createProductCategoriesWorkflow,
  createProductsWorkflow,
  updateProductsWorkflow,
  updateStoresWorkflow,
} from "@medusajs/medusa/core-flows"

/** Store metadata key: the demo catalog is written once, so later edits and deletions by the owner stay. */
const MARKER = "onebiz_demo_shop"

const CATEGORIES = [
  { name: "Bread", handle: "bread" },
  { name: "Pastry", handle: "pastry" },
  { name: "Cakes & cookies", handle: "cakes-cookies" },
]

type DemoProduct = {
  handle: string
  title: string
  category: string
  description: string
  /** The option that the variants differ by; products of the base seed keep theirs. */
  option: string
  variants: { title: string; price: number }[]
}

const PRODUCTS: DemoProduct[] = [
  product("sourdough-loaf", "Country Sourdough", "bread", "Our everyday loaf: a 24-hour rise, a dark crackling crust and an open, tangy crumb. Keeps well for four days.", [["Regular", 6]]),
  product("butter-croissant", "Butter Croissant", "pastry", "Three days of folding for crisp, honeyed layers. Made with butter and nothing pretending to be butter.", [["Regular", 2.5]]),
  product("cinnamon-roll", "Cinnamon Roll", "pastry", "Soft brioche dough rolled around brown sugar and Ceylon cinnamon, brushed with warm syrup.", [["Regular", 3.2]]),
  product("country-rye", "Country Rye", "bread", "A round rye loaf with a floury crust and a deep, malty flavour. Best with salted butter.", [["Half loaf", 3.8], ["Whole loaf", 6.8]]),
  product("seeded-loaf", "Seeded Loaf", "bread", "Wholegrain dough packed with pumpkin, sunflower and flax seeds, then rolled in more of them.", [["Regular", 6.4]]),
  product("baguette", "Baguette", "bread", "A thin, crisp crust and a light crumb. Eat it the same day, ideally on the way home.", [["Regular", 2.2]]),
  product("raisin-swirl", "Raisin Swirl", "pastry", "Buttery puff pastry, vanilla custard and plump raisins under a sugar glaze.", [["Regular", 3.4]]),
  product("apple-tart", "Apple Tart", "cakes-cookies", "Thin slices of apple fanned over almond cream in a short, buttery crust.", [["Small (4 servings)", 14], ["Large (8 servings)", 24]]),
  product("baked-cheesecake", "Baked Cheesecake", "cakes-cookies", "A tall, creamy cheesecake with a caramelised top. Baked slowly and left to rest overnight.", [["Slice", 4.5], ["Whole cake", 32]]),
  product("chocolate-chip-cookies", "Chocolate Chip Cookies", "cakes-cookies", "Crisp edges, soft centres and generous chunks of chocolate.", [["Box of 6", 7.5], ["Box of 12", 13.5]]),
  product("double-chocolate-cookies", "Double Chocolate Cookies", "cakes-cookies", "Dark cocoa dough, dark chocolate chunks and a pinch of sea salt.", [["Box of 6", 8], ["Box of 12", 14.5]]),
  product("macarons", "Raspberry Macarons", "cakes-cookies", "Delicate almond shells filled with raspberry ganache. Packed by hand.", [["Box of 6", 9.5], ["Box of 12", 18]]),
]

type Container = ExecArgs["container"]

/**
 * Optional second seed step for a store that should look like a real shop. It runs on every container start, does nothing
 * unless ONEBIZ_DEMO_ASSETS_URL (the public folder of the product photos) is set, and is safe to resume after a failure.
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

  const categoryIds = await ensureCategories(container)
  await ensureProducts(container, assetsUrl, categoryIds, store.default_sales_channel_id)
  await ensureInventoryLevels(container, store.default_location_id)
  await updateStoresWorkflow(container).run({
    input: { selector: { id: store.id }, update: { metadata: { ...store.metadata, [MARKER]: true } } },
  })
  logger.info("Seeded the demo shop")
}

async function ensureCategories(container: Container): Promise<Map<string, string>> {
  const existing = await container
    .resolve(Modules.PRODUCT)
    .listProductCategories({ handle: CATEGORIES.map((category) => category.handle) })
  const ids = new Map(existing.map((category) => [category.handle, category.id]))
  const missing = CATEGORIES.filter((category) => !ids.has(category.handle))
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
  assetsUrl: string,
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
    .listProducts({ handle: PRODUCTS.map((p) => p.handle) }, { take: PRODUCTS.length })
  const existingIds = new Map(existing.map((p) => [p.handle, p.id]))

  const content = (p: DemoProduct) => ({
    title: p.title,
    description: p.description,
    thumbnail: `${assetsUrl}/${p.handle}.jpg`,
    images: [{ url: `${assetsUrl}/${p.handle}.jpg` }],
    category_ids: [categoryIds.get(p.category)!],
  })

  for (const p of PRODUCTS.filter((candidate) => existingIds.has(candidate.handle))) {
    await updateProductsWorkflow(container).run({
      input: { selector: { id: existingIds.get(p.handle)! }, update: content(p) },
    })
  }

  const missing = PRODUCTS.filter((p) => !existingIds.has(p.handle))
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

function product(
  handle: string,
  title: string,
  category: string,
  description: string,
  variants: [string, number][],
): DemoProduct {
  return {
    handle,
    title,
    category,
    description,
    option: "Size",
    variants: variants.map(([variantTitle, price]) => ({ title: variantTitle, price })),
  }
}
