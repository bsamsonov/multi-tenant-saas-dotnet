import type { ReactNode } from 'react'

interface DataTableProps {
  readonly caption: string
  readonly head: readonly string[]
  /** Which columns hold numbers: they are right-aligned. */
  readonly numeric?: readonly number[]
  readonly children: ReactNode
}

export function DataTable({ caption, head, numeric = [], children }: DataTableProps) {
  return (
    <table className="data-table">
      <caption>{caption}</caption>
      <thead>
        <tr>
          {head.map((h, i) => (
            <th key={h} scope="col" className={numeric.includes(i) ? 'num' : undefined}>
              {h}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>{children}</tbody>
    </table>
  )
}

export function Cell({ children, numeric }: { children: ReactNode; numeric?: boolean }) {
  return <td className={numeric ? 'num' : undefined}>{children}</td>
}
