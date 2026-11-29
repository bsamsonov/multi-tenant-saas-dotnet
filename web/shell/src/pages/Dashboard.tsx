import type { ReactNode } from 'react'
import { AppLink } from '../components/AppLink.tsx'
import { useResource, type Resource } from '../api/useResource.ts'
import { formatMoney, formatPlanPrice } from '../format.ts'
import { modules, type ModuleInfo } from '../modules.ts'
import { useTenant } from '../tenant/TenantProvider.tsx'
import { ResourceNotice } from './ResourceNotice.tsx'
import { parseBillingStatement, parseCustomerList, parseReportSummary } from './parsers.ts'
import { SEGMENT_LABELS } from './segments.ts'

const moduleById = (id: ModuleInfo['id']): ModuleInfo => modules.find((m) => m.id === id)!

function Card({ title, resource, children }: { title: string; resource?: Resource<unknown>; children: ReactNode }) {
  return (
    <section className="card" aria-label={title} aria-busy={resource?.busy ?? false}>
      <h2>{title}</h2>
      {children}
    </section>
  )
}

function PlanCard() {
  const { state } = useTenant()
  const plan = state.status === 'ready' ? state.tenant.plan : null
  const catalog = state.status === 'ready' ? state.plans.find((p) => p.code === plan?.code) : undefined
  return (
    <Card title="Plan">
      <p>{plan ? plan.name : 'No plan'}</p>
      {catalog && <p>{formatPlanPrice(catalog.monthlyPrice)} per month</p>}
      <p>
        <AppLink href="/billing">Billing details</AppLink>
      </p>
    </Card>
  )
}

function CustomersCard() {
  const { accessOf } = useTenant()
  const access = accessOf(moduleById('crm'))
  const open = access.state === 'open'
  const resource = useResource(open ? '/api/platform/crm/customers?limit=1' : null, parseCustomerList)
  const { data } = resource
  return (
    <Card title="Customers" resource={resource}>
      {access.state === 'locked' ? (
        <Teaser text="Customers" access={access} href="/crm" linkText="Go to Customers" />
      ) : (
        <>
          <ResourceNotice resource={resource} what="customers" />
          {data !== undefined && (
            <>
              <p>{data.total} in total</p>
              <p>
                {SEGMENT_LABELS.new} {data.segments.new}, {SEGMENT_LABELS.repeat} {data.segments.repeat},{' '}
                {SEGMENT_LABELS.vip} {data.segments.vip}
              </p>
            </>
          )}
          <p>
            <AppLink href="/crm">All customers</AppLink>
          </p>
        </>
      )}
    </Card>
  )
}

function CommissionCard() {
  const resource = useResource('/api/platform/billing/statement', parseBillingStatement)
  const { data } = resource
  return (
    <Card title="Commission this month" resource={resource}>
      <ResourceNotice resource={resource} what="the commission" />
      {data !== undefined &&
        (data.commissions.length === 0 ? (
          <p>No commission yet.</p>
        ) : (
          <ul>
            {data.commissions.map((c, i) => (
              <li key={`${c.currencyCode}:${i}`}>
                Captured {formatMoney(c.capturedTotal, c.currencyCode)}, commission{' '}
                {formatMoney(c.commissionTotal, c.currencyCode)}
              </li>
            ))}
          </ul>
        ))}
    </Card>
  )
}

function SalesCard() {
  const { accessOf } = useTenant()
  const access = accessOf(moduleById('reports'))
  const resource = useResource(access.state === 'open' ? '/api/platform/reports/summary' : null, parseReportSummary)
  const { data } = resource
  return (
    <Card title="Sales this month" resource={resource}>
      {access.state === 'locked' ? (
        <Teaser text="Sales reports" access={access} href="/reports" linkText="Go to Reports" />
      ) : (
        <>
          <ResourceNotice resource={resource} what="sales" />
          {data !== undefined &&
            (data.currencies.length === 0 ? (
              <p>No orders yet.</p>
            ) : (
              <ul>
                {data.currencies.map((c, i) => (
                  <li key={`${c.currency}:${i}`}>
                    {c.ordersPlaced} {c.ordersPlaced === 1 ? 'order' : 'orders'}, revenue{' '}
                    {formatMoney(c.revenue, c.currency)}, net {formatMoney(c.netRevenue, c.currency)}
                  </li>
                ))}
              </ul>
            ))}
        </>
      )}
    </Card>
  )
}

/** A locked module's card: no request, only where to find it. */
function Teaser({
  text,
  access,
  href,
  linkText,
}: {
  text: string
  access: { readonly upgradeTo: { readonly name: string } | null }
  href: string
  linkText: string
}) {
  return (
    <>
      <p>
        {access.upgradeTo ? `${text} are available on ${access.upgradeTo.name}.` : `${text} are not available on your plan.`}
      </p>
      <p>
        <AppLink href={href}>{linkText}</AppLink>
      </p>
    </>
  )
}

export function DashboardPage() {
  return (
    <section>
      <h1>Dashboard</h1>
      <div className="cards">
        <PlanCard />
        <CustomersCard />
        <CommissionCard />
        <SalesCard />
      </div>
    </section>
  )
}
