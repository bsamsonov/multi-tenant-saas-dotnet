import type { ExecArgs } from "@medusajs/framework/types"
import {
  ContainerRegistrationKeys,
  Modules,
  ProductStatus,
} from "@medusajs/framework/utils"
import {
  createApiKeysWorkflow,
  createInventoryLevelsWorkflow,
  createProductsWorkflow,
  createRegionsWorkflow,
  createSalesChannelsWorkflow,
  createShippingOptionsWorkflow,
  createShippingProfilesWorkflow,
  createStockLocationsWorkflow,
  createTaxRegionsWorkflow,
  linkSalesChannelsToApiKeyWorkflow,
  linkSalesChannelsToStockLocationWorkflow,
  updateStoresWorkflow,
} from "@medusajs/medusa/core-flows"

/** The platform looks the storefront key up by this title, so keep both sides in sync. */
export const STOREFRONT_KEY_TITLE = "OneBiz storefront"

const COUNTRIES = ["de", "fr", "it", "es", "al"]

/**
 * Seeds one tenant's store. Runs on every container start and is idempotent:
 * the admin user is created once, and the catalog is seeded only while no storefront key exists.
 */
export default async function seedTenant({ container }: ExecArgs) {
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const tenantName = required("ONEBIZ_TENANT_NAME")

  await ensureAdminUser(container, required("MEDUSA_ADMIN_EMAIL"), required("MEDUSA_ADMIN_PASSWORD"))

  const apiKeys = container.resolve(Modules.API_KEY)
  const existing = await apiKeys.listApiKeys({ type: "publishable", title: STOREFRONT_KEY_TITLE })
  if (existing.length > 0) {
    logger.info(`Store for ${tenantName} is already seeded`)
    return
  }

  logger.info(`Seeding store for ${tenantName}`)
  const link = container.resolve(ContainerRegistrationKeys.LINK)
  const query = container.resolve(ContainerRegistrationKeys.QUERY)
  const fulfillment = container.resolve(Modules.FULFILLMENT)
  const [store] = await container.resolve(Modules.STORE).listStores()

  const {
    result: [salesChannel],
  } = await createSalesChannelsWorkflow(container).run({
    input: { salesChannelsData: [{ name: `${tenantName} webshop` }] },
  })

  await updateStoresWorkflow(container).run({
    input: {
      selector: { id: store.id },
      update: {
        name: tenantName,
        supported_currencies: [{ currency_code: "eur", is_default: true }],
        default_sales_channel_id: salesChannel.id,
      },
    },
  })

  const {
    result: [region],
  } = await createRegionsWorkflow(container).run({
    input: {
      regions: [
        { name: "Europe", currency_code: "eur", countries: COUNTRIES, payment_providers: ["pp_system_default"] },
      ],
    },
  })
  await createTaxRegionsWorkflow(container).run({
    input: COUNTRIES.map((country_code) => ({ country_code, provider_id: "tp_system" })),
  })

  const {
    result: [location],
  } = await createStockLocationsWorkflow(container).run({
    input: { locations: [{ name: `${tenantName} bakery`, address: { city: "Tirana", country_code: "AL", address_1: "" } }] },
  })
  await updateStoresWorkflow(container).run({
    input: { selector: { id: store.id }, update: { default_location_id: location.id } },
  })
  await link.create({
    [Modules.STOCK_LOCATION]: { stock_location_id: location.id },
    [Modules.FULFILLMENT]: { fulfillment_provider_id: "manual_manual" },
  })

  const profiles = await fulfillment.listShippingProfiles({ type: "default" })
  const shippingProfile =
    profiles[0] ??
    (
      await createShippingProfilesWorkflow(container).run({
        input: { data: [{ name: "Default Shipping Profile", type: "default" }] },
      })
    ).result[0]

  const fulfillmentSet = await fulfillment.createFulfillmentSets({
    name: `${tenantName} delivery`,
    type: "shipping",
    service_zones: [{ name: "Europe", geo_zones: COUNTRIES.map((country_code) => ({ country_code, type: "country" as const })) }],
  })
  await link.create({
    [Modules.STOCK_LOCATION]: { stock_location_id: location.id },
    [Modules.FULFILLMENT]: { fulfillment_set_id: fulfillmentSet.id },
  })

  await createShippingOptionsWorkflow(container).run({
    input: [
      {
        name: "Courier",
        price_type: "flat",
        provider_id: "manual_manual",
        service_zone_id: fulfillmentSet.service_zones[0].id,
        shipping_profile_id: shippingProfile.id,
        type: { label: "Courier", description: "Same-day delivery.", code: "courier" },
        prices: [
          { currency_code: "eur", amount: 3 },
          { region_id: region.id, amount: 3 },
        ],
        rules: [
          { attribute: "enabled_in_store", value: "true", operator: "eq" },
          { attribute: "is_return", value: "false", operator: "eq" },
        ],
      },
    ],
  })
  await linkSalesChannelsToStockLocationWorkflow(container).run({
    input: { id: location.id, add: [salesChannel.id] },
  })

  const products = [
    { title: "Sourdough loaf", handle: "sourdough-loaf", price: 6 },
    { title: "Butter croissant", handle: "butter-croissant", price: 2.5 },
    { title: "Cinnamon roll", handle: "cinnamon-roll", price: 3.2 },
  ]
  await createProductsWorkflow(container).run({
    input: {
      products: products.map((p) => ({
        title: `${tenantName} ${p.title}`,
        handle: p.handle,
        status: ProductStatus.PUBLISHED,
        shipping_profile_id: shippingProfile.id,
        options: [{ title: "Size", values: ["Regular"] }],
        variants: [
          {
            title: "Regular",
            sku: `${p.handle}-regular`,
            options: { Size: "Regular" },
            prices: [{ amount: p.price, currency_code: "eur" }],
          },
        ],
        sales_channels: [{ id: salesChannel.id }],
      })),
    },
  })

  const { data: inventoryItems } = await query.graph({ entity: "inventory_item", fields: ["id"] })
  await createInventoryLevelsWorkflow(container).run({
    input: {
      inventory_levels: inventoryItems.map((item) => ({
        location_id: location.id,
        stocked_quantity: 1000,
        inventory_item_id: item.id,
      })),
    },
  })

  // Created last: its presence marks the seed as complete, so an interrupted run is retried on the next start.
  const {
    result: [apiKey],
  } = await createApiKeysWorkflow(container).run({
    input: { api_keys: [{ title: STOREFRONT_KEY_TITLE, type: "publishable", created_by: "onebiz-seed" }] },
  })
  await linkSalesChannelsToApiKeyWorkflow(container).run({ input: { id: apiKey.id, add: [salesChannel.id] } })

  logger.info(`Seeded store for ${tenantName}`)
}

/** Same steps as `medusa user`, but safe to repeat. */
async function ensureAdminUser(container: ExecArgs["container"], email: string, password: string) {
  const users = container.resolve(Modules.USER)
  if ((await users.listUsers({ email })).length > 0) {
    return
  }

  const auth = container.resolve(Modules.AUTH)
  const { success, authIdentity, error } = await auth.register("emailpass", { body: { email, password } })
  if (!success || !authIdentity) {
    throw new Error(`Cannot register the store admin: ${error}`)
  }

  const user = await users.createUsers({ email })
  await auth.updateAuthIdentities({ id: authIdentity.id, app_metadata: { user_id: user.id } })
}

function required(name: string): string {
  const value = process.env[name]
  if (!value) {
    throw new Error(`Environment variable ${name} is required`)
  }
  return value
}
