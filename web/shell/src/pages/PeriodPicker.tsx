const PERIOD = /^\d{4}-(0[1-9]|1[0-2])$/

/** The picker's value as a query string: only a well-formed YYYY-MM is sent, anything else is the server default. */
export function periodQuery(value: string): string {
  return PERIOD.test(value) ? `?period=${value}` : ''
}

/** The value starts empty (the server's current month); clearing it goes back to that. */
export function PeriodPicker({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  return (
    <label className="period-picker">
      Period
      <input type="month" value={value} onChange={(event) => onChange(event.target.value)} />
    </label>
  )
}
