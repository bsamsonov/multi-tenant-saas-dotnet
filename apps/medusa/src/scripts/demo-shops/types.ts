export type DemoCategory = { name: string; handle: string }

export type DemoProduct = {
  handle: string
  title: string
  /** Handle of one of the categories of the same shop. */
  category: string
  description: string
  /** The option that the variants differ by; products of the base seed keep theirs. */
  option: string
  variants: { title: string; price: number }[]
}

/**
 * One demo catalog. Products whose handle is also in the base seed (seed-tenant.ts) get the new title, description, photo and
 * category; their SKU, handle, variant and price stay as the base seed made them.
 */
export type DemoShop = {
  name: string
  /** Sub folder of the demo photos (the part of ONEBIZ_DEMO_ASSETS_URL after the base); empty: the base folder itself. */
  photoFolder: string
  categories: DemoCategory[]
  products: DemoProduct[]
}

/** The catalog used when ONEBIZ_DEMO_SHOP is not set, so a store configured before the variable existed keeps its content. */
export const DEFAULT_DEMO_SHOP = "golden-crust"

/** Picks a catalog by name; an unknown name is a configuration error that lists the valid names. */
export function resolveDemoShop(shops: readonly DemoShop[], name: string | undefined): DemoShop {
  const wanted = name?.trim() || DEFAULT_DEMO_SHOP
  const shop = shops.find((candidate) => candidate.name === wanted)
  if (!shop) {
    throw new Error(
      `Unknown demo shop "${wanted}" in ONEBIZ_DEMO_SHOP. Known names: ${shops.map((candidate) => candidate.name).join(", ")}.`,
    )
  }

  return shop
}
