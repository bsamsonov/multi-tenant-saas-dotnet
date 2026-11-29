import { render, screen, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import App from './App.tsx'
import { modules } from './modules.ts'

describe('App', () => {
  it('shows the product name in the banner', () => {
    render(<App />)
    expect(within(screen.getByRole('banner')).getByText('OneBiz')).toBeInTheDocument()
  })

  it('lists every module in the navigation, in catalog order', () => {
    render(<App />)
    const items = within(screen.getByRole('navigation')).getAllByRole('listitem')
    expect(items.map((i) => i.textContent)).toEqual(modules.map((m) => m.title))
  })

  it('renders the main landmark', () => {
    render(<App />)
    expect(screen.getByRole('main')).toBeInTheDocument()
  })

  it('does not offer links yet', () => {
    render(<App />)
    expect(screen.queryAllByRole('link')).toHaveLength(0)
  })
})

describe('module catalog', () => {
  it('has unique ids', () => {
    const ids = modules.map((m) => m.id)
    expect(new Set(ids).size).toBe(ids.length)
  })
})
