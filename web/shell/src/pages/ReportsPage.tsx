import { useState } from 'react'
import { AppLink } from '../components/AppLink.tsx'
import { useResource } from '../api/useResource.ts'
import { customerName, formatDate, formatMoney } from '../format.ts'
import { Cell, DataTable } from './Table.tsx'
import { PeriodPicker, periodQuery } from './PeriodPicker.tsx'
import { ResourceNotice, PERIOD_FORMAT_MESSAGE } from './ResourceNotice.tsx'
import { parseReportSummary } from './parsers.ts'

export const NO_ORDERS_MESSAGE = 'No orders in this period.'

export const reportsPath = (period: string) => `/api/platform/reports/summary${periodQuery(period)}`

export function ReportsPage() {
  const [period, setPeriod] = useState('')
  const resource = useResource(reportsPath(period), parseReportSummary)
  const { data } = resource

  return (
    <section aria-busy={resource.busy}>
      <h1>Reports</h1>
      <PeriodPicker value={period} onChange={setPeriod} />
      <ResourceNotice resource={resource} what="reports" invalidFallback={PERIOD_FORMAT_MESSAGE} />
      {data !== undefined && (
        <>
          <p>
            Showing {data.period}. Generated {formatDate(data.generatedAt)}.
          </p>
          {data.currencies.length === 0 && data.daily.length === 0 && data.topCustomers.length === 0 ? (
            <p>{NO_ORDERS_MESSAGE}</p>
          ) : (
            <>
              {data.currencies.length > 0 && (
                <DataTable
                  caption="Summary by currency"
                  head={['Currency', 'Orders', 'Order value', 'Revenue', 'Commission', 'Net revenue']}
                  numeric={[1, 2, 3, 4, 5]}
                >
                  {data.currencies.map((c, i) => (
                    <tr key={`${c.currency}:${i}`}>
                      <Cell>{c.currency.toUpperCase()}</Cell>
                      <Cell numeric>{c.ordersPlaced}</Cell>
                      <Cell numeric>{formatMoney(c.orderValue, c.currency)}</Cell>
                      <Cell numeric>{formatMoney(c.revenue, c.currency)}</Cell>
                      <Cell numeric>{formatMoney(c.commission, c.currency)}</Cell>
                      <Cell numeric>{formatMoney(c.netRevenue, c.currency)}</Cell>
                    </tr>
                  ))}
                </DataTable>
              )}
              {data.daily.length > 0 && (
                <DataTable caption="Daily" head={['Date', 'Currency', 'Orders', 'Revenue']} numeric={[2, 3]}>
                  {data.daily.map((d, i) => (
                    <tr key={`${d.date}|${d.currency}|${i}`}>
                      <Cell>{formatDate(d.date)}</Cell>
                      <Cell>{d.currency.toUpperCase()}</Cell>
                      <Cell numeric>{d.ordersPlaced}</Cell>
                      <Cell numeric>{formatMoney(d.revenue, d.currency)}</Cell>
                    </tr>
                  ))}
                </DataTable>
              )}
              {data.topCustomers.length > 0 && (
                <DataTable caption="Top customers" head={['Customer', 'Revenue', 'Orders']} numeric={[1, 2]}>
                  {data.topCustomers.map((c, i) => (
                    <tr key={`${c.customerId}|${c.currency}|${i}`}>
                      <Cell>
                        <AppLink href={`/crm/${encodeURIComponent(c.customerId)}`}>{customerName(c.email)}</AppLink>
                      </Cell>
                      <Cell numeric>{formatMoney(c.revenue, c.currency)}</Cell>
                      <Cell numeric>{c.orders}</Cell>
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
