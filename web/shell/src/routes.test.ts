import { describe, expect, it } from 'vitest'
import { isOpenPath, matchOpenOrder, matchRoute } from './routes.ts'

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

describe('matchOpenOrder', () => {
  it('validates both segments and builds the target from them', () => {
    expect(matchOpenOrder('/open/bakery-a/orders/order_01-X')).toEqual({
      slug: 'bakery-a',
      orderId: 'order_01-X',
      target: '/apps/commerce/app/orders/order_01-X?onebiz-tenant=bakery-a',
    })
    expect(matchOpenOrder('/open/bakery-a/orders/order_1/')?.orderId).toBe('order_1')
    expect(matchOpenOrder('/open/bakery%2Da/orders/o%5F1')).toMatchObject({ slug: 'bakery-a', orderId: 'o_1' })
  })

  it('accepts the shortest and the longest slug and order id', () => {
    expect(matchOpenOrder('/open/a1b/orders/x')).not.toBeNull()
    expect(matchOpenOrder(`/open/${'a'.repeat(40)}/orders/${'o'.repeat(64)}`)).not.toBeNull()
  })

  it.each([
    '/open/ab/orders/x',
    `/open/${'a'.repeat(41)}/orders/x`,
    '/open/Bakery/orders/x',
    '/open/-bakery/orders/x',
    '/open/bakery-/orders/x',
    '/open/bak_ery/orders/x',
    '/open/bakery-a/orders/',
    `/open/bakery-a/orders/${'o'.repeat(65)}`,
    '/open/bakery-a/orders/a%20b',
    '/open/bakery-a/orders/a%2Fb',
    '/open/bakery-a/orders/%E0%A4%A',
    '/open/bakery-a/orders/a.b',
    '/open/bakery-a/orders/x/y',
    '/open/bakery-a/orders',
    '/open/bakery-a',
    '/open',
    '/opened/bakery-a/orders/x',
    '/crm/bakery-a',
  ])('rejects %s', (path) => {
    expect(matchOpenOrder(path)).toBeNull()
  })
})

describe('isOpenPath', () => {
  it.each([
    ['/open', true],
    ['/open/', true],
    ['/open/x/orders/y', true],
    ['/opened', false],
    ['/', false],
    ['/crm/open', false],
  ])('%s is %s', (path, expected) => {
    expect(isOpenPath(path)).toBe(expected)
  })
})
