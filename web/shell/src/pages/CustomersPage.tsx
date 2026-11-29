import { useEffect, useState } from 'react'
import { AppLink } from '../components/AppLink.tsx'
import { useResource } from '../api/useResource.ts'
import { customerName, formatDate, formatMoneyList } from '../format.ts'
import { Cell, DataTable } from './Table.tsx'
import { ResourceNotice } from './ResourceNotice.tsx'
import { SEGMENT_LABELS } from './segments.ts'
import { parseCustomerList } from './parsers.ts'
import type { CustomerSegment } from './types.ts'

export const PAGE_SIZE = 25

type Filter = 'all' | CustomerSegment

const FILTERS: readonly { readonly id: Filter; readonly label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'new', label: SEGMENT_LABELS.new },
  { id: 'repeat', label: SEGMENT_LABELS.repeat },
  { id: 'vip', label: SEGMENT_LABELS.vip },
]

export function customersPath(filter: Filter, offset: number): string {
  const query = new URLSearchParams()
  if (filter !== 'all') {
    query.set('segment', filter)
  }

  query.set('limit', String(PAGE_SIZE))
  query.set('offset', String(offset))
  return `/api/platform/crm/customers?${query}`
}

function filterOfPath(path: string | null): Filter | null {
  if (path === null) {
    return null
  }

  const segment = new URL(path, 'https://shell.invalid').searchParams.get('segment')
  return segment === 'new' || segment === 'repeat' || segment === 'vip' ? segment : 'all'
}

export function CustomersPage() {
  const [view, setView] = useState<{ filter: Filter; offset: number }>({ filter: 'all', offset: 0 })
  const path = customersPath(view.filter, view.offset)
  const resource = useResource(path, parseCustomerList)
  const { data } = resource

  // The total of what the buttons page through: only when the data on screen is for the selected filter.
  const total = data !== undefined && filterOfPath(resource.loadedPath) === view.filter ? data.total : null
  const hasPrevious = view.offset > 0
  const hasNext = total !== null && view.offset + PAGE_SIZE < total

  // The segment may have shrunk since the last page was loaded: an answer past its total moves to the last page that
  // exists (offset 0 when nothing is left) and loads it once. The deps are primitives, so this runs once per answer.
  const answeredTotal = resource.status === 'ready' && resource.loadedPath === path && data !== undefined ? data.total : null
  useEffect(() => {
    if (answeredTotal === null || view.offset === 0 || view.offset < answeredTotal) {
      return
    }

    const offset = answeredTotal === 0 ? 0 : Math.floor((answeredTotal - 1) / PAGE_SIZE) * PAGE_SIZE
    setView((v) => (v.offset === view.offset && v.filter === view.filter ? { ...v, offset } : v))
  }, [answeredTotal, view.offset, view.filter])

  // Functional updates: the last click wins and the offset stays inside [0, last page], however fast the clicks come.
  const select = (filter: Filter) => setView({ filter, offset: 0 })
  const previous = () => setView((v) => ({ ...v, offset: Math.max(0, v.offset - PAGE_SIZE) }))
  const next = () =>
    setView((v) => (total !== null && v.filter === view.filter && v.offset + PAGE_SIZE < total ? { ...v, offset: v.offset + PAGE_SIZE } : v))

  return (
    <section aria-busy={resource.busy}>
      <h1>Customers</h1>
      <div role="group" aria-label="Segment" className="filter-bar">
        {FILTERS.map((f) => (
          <button key={f.id} type="button" aria-pressed={view.filter === f.id} onClick={() => select(f.id)}>
            {f.label}
          </button>
        ))}
      </div>
      <ResourceNotice resource={resource} what="customers" />
      {data !== undefined && (
        <>
          <p>Total: {data.total}</p>
          {data.customers.length === 0 ? (
            <p>No customers found.</p>
          ) : (
            <DataTable
              caption="Customers"
              head={['Email', 'Segment', 'Orders', 'Lifetime value', 'Last order']}
              numeric={[2]}
            >
              {data.customers.map((c, i) => (
                <tr key={`${c.customerId}:${i}`}>
                  <Cell>
                    <AppLink href={`/crm/${encodeURIComponent(c.customerId)}`}>{customerName(c.email)}</AppLink>
                  </Cell>
                  <Cell>{SEGMENT_LABELS[c.segment]}</Cell>
                  <Cell numeric>{c.orderCount}</Cell>
                  <Cell>{formatMoneyList(c.lifetimeValue)}</Cell>
                  <Cell>{formatDate(c.lastOrderAt)}</Cell>
                </tr>
              ))}
            </DataTable>
          )}
          <div className="pager">
            <button type="button" disabled={!hasPrevious} onClick={previous}>
              Previous
            </button>
            <button type="button" disabled={!hasNext} onClick={next}>
              Next
            </button>
          </div>
        </>
      )}
    </section>
  )
}
