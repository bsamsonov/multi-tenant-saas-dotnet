import { AppLink } from '../components/AppLink.tsx'
import { useResource } from '../api/useResource.ts'
import { customerName, formatDate, formatMoney, formatMoneyList, NO_DATA } from '../format.ts'
import { Cell, DataTable } from './Table.tsx'
import { ResourceNotice } from './ResourceNotice.tsx'
import { PAYMENT_LABELS, SEGMENT_LABELS } from './segments.ts'
import { parseCustomerProfile } from './parsers.ts'

export const CUSTOMER_NOT_FOUND_MESSAGE = 'Customer not found.'

export function CustomerProfilePage({ customerId }: { customerId: string }) {
  const resource = useResource(`/api/platform/crm/customers/${encodeURIComponent(customerId)}`, parseCustomerProfile)
  const { data } = resource

  return (
    <section aria-busy={resource.busy}>
      <p>
        <AppLink href="/crm">Back to customers</AppLink>
      </p>
      <h1>Customer</h1>
      {resource.status === 'notFound' ? (
        <p role="alert">{CUSTOMER_NOT_FOUND_MESSAGE}</p>
      ) : (
        <ResourceNotice resource={resource} what="this customer" />
      )}
      {data !== undefined && (
        <>
          <dl className="facts">
            <dt>Email</dt>
            <dd>{customerName(data.email)}</dd>
            <dt>Segment</dt>
            <dd>{SEGMENT_LABELS[data.segment]}</dd>
            <dt>Account</dt>
            <dd>{data.hasAccount ? 'Yes' : 'No'}</dd>
            <dt>First order</dt>
            <dd>{formatDate(data.firstOrderAt)}</dd>
            <dt>Last order</dt>
            <dd>{formatDate(data.lastOrderAt)}</dd>
            <dt>Lifetime value</dt>
            <dd>{formatMoneyList(data.lifetimeValue)}</dd>
          </dl>
          {data.orders.length === 0 ? (
            <p>No orders yet.</p>
          ) : (
            <DataTable caption="Orders" head={['Order', 'Placed', 'Total', 'Payment', 'Captured']} numeric={[2]}>
              {data.orders.map((o, i) => (
                <tr key={`${o.orderId}:${i}`}>
                  <Cell>#{o.displayId}</Cell>
                  <Cell>{formatDate(o.placedAt)}</Cell>
                  <Cell numeric>{formatMoney(o.total, o.currencyCode)}</Cell>
                  <Cell>{PAYMENT_LABELS[o.paymentStatus]}</Cell>
                  <Cell>
                    {o.capturedAmount === null ? NO_DATA : `${formatMoney(o.capturedAmount, o.currencyCode)} on ${formatDate(o.capturedAt)}`}
                  </Cell>
                </tr>
              ))}
            </DataTable>
          )}
        </>
      )}
    </section>
  )
}
