import { describe, expect, it } from 'vitest'
import { matchRoute } from './routes.ts'

describe('matchRoute', () => {
  it.each([
    ['/', 'dashboard'],
    ['/crm', 'crm'],
    ['/commerce', 'commerce'],
    ['/website', 'website'],
    ['/reports', 'reports'],
    ['/billing', 'billing'],
    ['/billing/', 'billing'],
    ['/crm/', 'crm'],
  ])('%s is the %s page without a customer', (path, id) => {
    const match = matchRoute(path)
    expect(match?.module.id).toBe(id)
    expect(match?.customerId).toBeUndefined()
  })

  it('opens the customer profile for /crm/{id}', () => {
    const match = matchRoute('/crm/cus_01')
    expect(match?.module.id).toBe('crm')
    expect(match?.customerId).toBe('cus_01')
  })

  it('decodes an escaped id', () => {
    expect(matchRoute('/crm/cus%20x')?.customerId).toBe('cus x')
    expect(matchRoute('/crm/a%2Fb')?.customerId).toBe('a/b')
    expect(matchRoute('/crm/%D0%B0')?.customerId).toBe('а')
  })

  it('ignores a trailing slash after the id', () => {
    expect(matchRoute('/crm/cus_01/')?.customerId).toBe('cus_01')
  })

  it('is not found for a malformed escape', () => {
    expect(matchRoute('/crm/%E0%A4%A')).toBeNull()
    expect(matchRoute('/crm/%')).toBeNull()
  })

  it.each(['/crm/a/b', '/billing/x', '/reports/2026-11', '/nope', '/crm//a', '/commerce/x'])(
    '%s is not found',
    (path) => {
      expect(matchRoute(path)).toBeNull()
    },
  )
})
