import type { ExecArgs, LinkDefinition } from "@medusajs/framework/types"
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

const SEED_PRODUCTS = [
  { title: "Sourdough loaf", handle: "sourdough-loaf", price: 6 },
  { title: "Butter croissant", handle: "butter-croissant", price: 2.5 },
  { title: "Cinnamon roll", handle: "cinnamon-roll", price: 3.2 },
]

type Container = ExecArgs["container"]

/**
 * Seeds one tenant's store. Runs on every container start and is idempotent:
 * every step reuses existing records so a partial run can be safely resumed,
 * and the storefront key is created last as a fast-path completion marker.
 */
export default async function seedTenant({ container }: ExecArgs) {
  const logger = container.resolve(ContainerRegistrationKeys.LOGGER)
  const tenantName = required("ONEBIZ_TENANT_NAME")

  await ensureAdminUser(container, required("MEDUSA_ADMIN_EMAIL"), required("MEDUSA_ADMIN_PASSWORD"))

  const apiKeys = container.resolve(Modules.API_KEY)
  const existingKeys = await apiKeys.listApiKeys({ type: "publishable", title: STOREFRONT_KEY_TITLE })
  if (existingKeys.length > 0) {
    logger.info(`Store for ${tenantName} is already seeded`)
    return
  }

  logger.info(`Seeding store for ${tenantName}`)
  const [store] = await container.resolve(Modules.STORE).listStores()

  const salesChannel = await findOrCreateSalesChannel(container, `${tenantName} webshop`)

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

  const region = await findOrCreateRegion(container)
  await ensureTaxRegions(container)

  const location = await findOrCreateStockLocation(container, `${tenantName} bakery`)
  await updateStoresWorkflow(container).run({
    input: { selector: { id: store.id }, update: { default_location_id: location.id } },
  })

  await ensureLink(container, {
    [Modules.STOCK_LOCATION]: { stock_location_id: location.id },
    [Modules.FULFILLMENT]: { fulfillment_provider_id: "manual_manual" },
  })

  const shippingProfile = await findOrCreateShippingProfile(container)
  const fulfillmentSet = await findOrCreateFulfillmentSet(container, `${tenantName} delivery`)

  await ensureLink(container, {
    [Modules.STOCK_LOCATION]: { stock_location_id: location.id },
    [Modules.FULFILLMENT]: { fulfillment_set_id: fulfillmentSet.id },
  })

  await ensureShippingOption(container, fulfillmentSet.service_zones[0].id, shippingProfile.id, region.id)
  await ensureSalesChannelLocationLink(container, salesChannel.id, location.id)
  await ensureProducts(container, tenantName, shippingProfile.id, salesChannel.id)
  await ensureInventoryLevels(container, location.id)

  // Created last: its presence marks the seed as complete, so an interrupted run is retried on the next start.
  const {
    result: [apiKey],
  } = await createApiKeysWorkflow(container).run({
    input: { api_keys: [{ title: STOREFRONT_KEY_TITLE, type: "publishable", created_by: "onebiz-seed" }] },
  })
  await linkSalesChannelsToApiKeyWorkflow(container).run({ input: { id: apiKey.id, add: [salesChannel.id] } })

  logger.info(`Seeded store for ${tenantName}`)
}

/** Same steps as `medusa user`, but safe to repeat after a partial failure. */
async function ensureAdminUser(container: Container, email: string, password: string) {
  const users = container.resolve(Modules.USER)
  if ((await users.listUsers({ email })).length > 0) {
    return
  }

  const auth = container.resolve(Modules.AUTH)
  const [existingProvider] = await auth.listProviderIdentities({
    entity_id: email,
    provider: "emailpass",
  })

  let authIdentityId = existingProvider?.auth_identity_id
  if (!authIdentityId) {
    const { success, authIdentity, error } = await auth.register("emailpass", { body: { email, password } })
    if (!success || !authIdentity) {
      throw new Error(`Cannot register the store admin: ${error}`)
    }
    authIdentityId = authIdentity.id
  }

  const user = await users.createUsers({ email })
  await auth.updateAuthIdentities({ id: authIdentityId, app_metadata: { user_id: user.id } })
}

async function findOrCreateSalesChannel(container: Container, name: string) {
  const salesChannels = container.resolve(Modules.SALES_CHANNEL)
  const [existing] = await salesChannels.listSalesChannels({ name })
  if (existing) {
    return existing
  }

  const {
    result: [created],
  } = await createSalesChannelsWorkflow(container).run({
    input: { salesChannelsData: [{ name }] },
  })
  return created
}

async function findOrCreateRegion(container: Container) {
  const regions = container.resolve(Modules.REGION)
  const [existing] = await regions.listRegions({ name: "Europe" })
  if (existing) {
    return existing
  }

  const {
    result: [created],
  } = await createRegionsWorkflow(container).run({
    input: {
      regions: [
        { name: "Europe", currency_code: "eur", countries: COUNTRIES, payment_providers: ["pp_system_default"] },
      ],
    },
  })
  return created
}

async function ensureTaxRegions(container: Container) {
  const tax = container.resolve(Modules.TAX)
  const existing = await tax.listTaxRegions({ country_code: COUNTRIES }, { take: COUNTRIES.length })
  const existingCodes = new Set(existing.map((region) => region.country_code.toLowerCase()))
  const missing = COUNTRIES.filter((country_code) => !existingCodes.has(country_code))
  if (missing.length === 0) {
    return
  }

  await createTaxRegionsWorkflow(container).run({
    input: missing.map((country_code) => ({ country_code, provider_id: "tp_system" })),
  })
}

async function findOrCreateStockLocation(container: Container, name: string) {
  const stockLocations = container.resolve(Modules.STOCK_LOCATION)
  const [existing] = await stockLocations.listStockLocations({ name })
  if (existing) {
    return existing
  }

  const {
    result: [created],
  } = await createStockLocationsWorkflow(container).run({
    input: { locations: [{ name, address: { city: "Tirana", country_code: "AL", address_1: "" } }] },
  })
  return created
}

async function ensureLink(container: Container, definition: LinkDefinition) {
  const link = container.resolve(ContainerRegistrationKeys.LINK)
  const existing = await link.list(definition)
  if (existing.length === 0) {
    await link.create(definition)
  }
}

async function findOrCreateShippingProfile(container: Container) {
  const fulfillment = container.resolve(Modules.FULFILLMENT)
  const [existing] = await fulfillment.listShippingProfiles({ type: "default" })
  if (existing) {
    return existing
  }

  const {
    result: [created],
  } = await createShippingProfilesWorkflow(container).run({
    input: { data: [{ name: "Default Shipping Profile", type: "default" }] },
  })
  return created
}

async function findOrCreateFulfillmentSet(container: Container, name: string) {
  const fulfillment = container.resolve(Modules.FULFILLMENT)
  const [existing] = await fulfillment.listFulfillmentSets({ name }, { relations: ["service_zones"] })
  if (existing) {
    return existing
  }

  return fulfillment.createFulfillmentSets({
    name,
    type: "shipping",
    service_zones: [
      { name: "Europe", geo_zones: COUNTRIES.map((country_code) => ({ country_code, type: "country" as const })) },
    ],
  })
}

async function ensureShippingOption(
  container: Container,
  serviceZoneId: string,
  shippingProfileId: string,
  regionId: string,
) {
  const fulfillment = container.resolve(Modules.FULFILLMENT)
  const existing = await fulfillment.listShippingOptions({ name: "Courier" })
  if (existing.length > 0) {
    return
  }

  await createShippingOptionsWorkflow(container).run({
    input: [
      {
        name: "Courier",
        price_type: "flat",
        provider_id: "manual_manual",
        service_zone_id: serviceZoneId,
        shipping_profile_id: shippingProfileId,
        type: { label: "Courier", description: "Same-day delivery.", code: "courier" },
        prices: [
          { currency_code: "eur", amount: 3 },
          { region_id: regionId, amount: 3 },
        ],
        rules: [
          { attribute: "enabled_in_store", value: "true", operator: "eq" },
          { attribute: "is_return", value: "false", operator: "eq" },
        ],
      },
    ],
  })
}

async function ensureSalesChannelLocationLink(container: Container, salesChannelId: string, locationId: string) {
  const link = container.resolve(ContainerRegistrationKeys.LINK)
  const existing = await link.list({
    [Modules.SALES_CHANNEL]: { sales_channel_id: salesChannelId },
    [Modules.STOCK_LOCATION]: { stock_location_id: locationId },
  })
  if (existing.length === 0) {
    await linkSalesChannelsToStockLocationWorkflow(container).run({
      input: { id: locationId, add: [salesChannelId] },
    })
  }
}

async function ensureProducts(
  container: Container,
  tenantName: string,
  shippingProfileId: string,
  salesChannelId: string,
) {
  const products = container.resolve(Modules.PRODUCT)
  const existing = await products.listProducts(
    { handle: SEED_PRODUCTS.map((p) => p.handle) },
    { take: SEED_PRODUCTS.length },
  )
  const existingHandles = new Set(existing.map((p) => p.handle))
  const missing = SEED_PRODUCTS.filter((p) => !existingHandles.has(p.handle))
  if (missing.length === 0) {
    return
  }

  await createProductsWorkflow(container).run({
    input: {
      products: missing.map((p) => ({
        title: `${tenantName} ${p.title}`,
        handle: p.handle,
        status: ProductStatus.PUBLISHED,
        shipping_profile_id: shippingProfileId,
        options: [{ title: "Size", values: ["Regular"] }],
        variants: [
          {
            title: "Regular",
            sku: `${p.handle}-regular`,
            options: { Size: "Regular" },
            prices: [{ amount: p.price, currency_code: "eur" }],
          },
        ],
        sales_channels: [{ id: salesChannelId }],
      })),
    },
  })
}

async function ensureInventoryLevels(container: Container, locationId: string) {
  const query = container.resolve(ContainerRegistrationKeys.QUERY)
  const { data: inventoryItems } = await query.graph({ entity: "inventory_item", fields: ["id"] })
  const itemIds = inventoryItems.map((item) => item.id)
  if (itemIds.length === 0) {
    return
  }

  const inventory = container.resolve(Modules.INVENTORY)
  const existing = await inventory.listInventoryLevels(
    { location_id: locationId, inventory_item_id: itemIds },
    { take: itemIds.length },
  )
  const existingItemIds = new Set(existing.map((level) => level.inventory_item_id))
  const missingItemIds = itemIds.filter((id) => !existingItemIds.has(id))
  if (missingItemIds.length === 0) {
    return
  }

  await createInventoryLevelsWorkflow(container).run({
    input: {
      inventory_levels: missingItemIds.map((inventory_item_id) => ({
        location_id: locationId,
        stocked_quantity: 1000,
        inventory_item_id,
      })),
    },
  })
}

function required(name: string): string {
  const value = process.env[name]
  if (!value) {
    throw new Error(`Environment variable ${name} is required`)
  }
  return value
}
