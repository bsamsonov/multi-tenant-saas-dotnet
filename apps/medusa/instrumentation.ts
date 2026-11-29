import { registerOtel } from "@medusajs/medusa"
import { resourceFromAttributes } from "@medusajs/framework/opentelemetry/resources"
import { OTLPTraceExporter } from "@opentelemetry/exporter-trace-otlp-grpc"

/**
 * Sends this store's traces to the OTLP endpoint of the dashboard. Off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set
 * (the AppHost sets it), so a store started on its own stays silent. The exporter reads the endpoint and headers
 * from the standard OTEL_EXPORTER_OTLP_* variables.
 *
 * The tenant slug is a resource attribute (`onebiz.tenant_slug`), taken from the deployment, never from a request.
 * `query` instrumentation stays off: one span per internal data fetch is noise next to the event publish spans.
 */
export function register() {
  if (!process.env.OTEL_EXPORTER_OTLP_ENDPOINT?.trim()) {
    return
  }

  const tenantSlug = process.env.ONEBIZ_TENANT_SLUG?.trim()
  const serviceName = process.env.OTEL_SERVICE_NAME?.trim() || `medusa-${tenantSlug ?? "store"}`

  registerOtel({
    serviceName,
    exporter: new OTLPTraceExporter(),
    resource: resourceFromAttributes({
      "service.name": serviceName,
      ...(tenantSlug ? { "onebiz.tenant_slug": tenantSlug } : {}),
    }),
    instrument: {
      http: true,
      workflows: true,
    },
  })
}
