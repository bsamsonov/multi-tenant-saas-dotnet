import { useState } from 'react'
import { useResource } from '../api/useResource.ts'
import { formatDate, formatMoney, formatPlanPrice } from '../format.ts'
import { Cell, DataTable } from './Table.tsx'
import { PeriodPicker, periodQuery } from './PeriodPicker.tsx'
import { ResourceNotice, PERIOD_FORMAT_MESSAGE } from './ResourceNotice.tsx'
import { parseBillingStatement } from './parsers.ts'

export const NO_ENTRIES_MESSAGE = 'No commission entries in this period.'

export const billingPath = (period: string) => `/api/platform/billing/statement${periodQuery(period)}`

export function BillingPage() {
  const [period, setPeriod] = useState('')
  const resource = useResource(billingPath(period), parseBillingStatement)
  const { data } = resource

  return (
    <section aria-busy={resource.busy}>
      <h1>Billing</h1>
      <PeriodPicker value={period} onChange={setPeriod} />
      <ResourceNotice resource={resource} what="the billing statement" invalidFallback={PERIOD_FORMAT_MESSAGE} />
      {data !== undefined && (
        <>
          <p>Showing {data.period}.</p>
          <p>
            {data.subscription
              ? `Plan ${data.subscription.planCode}, ${formatPlanPrice(data.subscription.monthlyPrice)} per month.`
              : 'No active subscription'}
          </p>
          {data.entries.length === 0 && data.commissions.length === 0 ? (
            <p>{NO_ENTRIES_MESSAGE}</p>
          ) : (
            <>
              {data.commissions.length > 0 && (
                <DataTable
                  caption="Commission by currency"
                  head={['Currency', 'Captured', 'Commission', 'Entries']}
                  numeric={[1, 2, 3]}
                >
                  {data.commissions.map((c, i) => (
                    <tr key={`${c.currencyCode}:${i}`}>
                      <Cell>{c.currencyCode.toUpperCase()}</Cell>
                      <Cell numeric>{formatMoney(c.capturedTotal, c.currencyCode)}</Cell>
                      <Cell numeric>{formatMoney(c.commissionTotal, c.currencyCode)}</Cell>
                      <Cell numeric>{c.entries}</Cell>
                    </tr>
                  ))}
                </DataTable>
              )}
              {data.entries.length > 0 && (
                <DataTable
                  caption="Commission entries"
                  head={['Captured at', 'Order', 'Captured', 'Rate', 'Commission']}
                  numeric={[2, 3, 4]}
                >
                  {data.entries.map((e, i) => (
                    <tr key={`${e.paymentId}:${e.capturedAt}:${i}`}>
                      <Cell>{formatDate(e.capturedAt)}</Cell>
                      <Cell>{e.orderId}</Cell>
                      <Cell numeric>{formatMoney(e.capturedAmount, e.currencyCode)}</Cell>
                      <Cell numeric>{e.ratePercent}%</Cell>
                      <Cell numeric>{formatMoney(e.commissionAmount, e.currencyCode)}</Cell>
                    </tr>
                  ))}
                </DataTable>
              )}
            </>
          )}
        </>
      )}
    </section>
  )
}
