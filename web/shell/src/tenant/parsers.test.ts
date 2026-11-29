import { describe, expect, it } from 'vitest'
import { parsePlans, parseTenant } from './parsers.ts'

const plan = { code: 'free', name: 'Free', since: '2026-01-01T00:00:00Z', modules: ['crm', 'commerce'] }
const tenant = { slug: 'bakery-a', name: 'Bakery A', releaseChannel: 'stable', plan, commerce: { region: 'eu' } }
const planItem = {
  code: 'growth',
  name: 'Growth',
  monthlyPrice: 29,
  transactionFeePercent: 1.5,
  maxUsers: 10,
  modules: ['crm', 'website'],
  sortOrder: 20,
}

describe('parseTenant', () => {
  it('accepts a valid payload', () => {
    expect(parseTenant(tenant)).toEqual(tenant)
  })

  it('accepts a tenant without a plan or commerce', () => {
    expect(parseTenant({ ...tenant, plan: null, commerce: null })).toMatchObject({ plan: null, commerce: null })
  })

  it.each([
    ['not an object', 'x'],
    ['null', null],
    ['no slug', { ...tenant, slug: undefined }],
    ['numeric name', { ...tenant, name: 3 }],
    ['no releaseChannel', { ...tenant, releaseChannel: undefined }],
    ['plan modules not strings', { ...tenant, plan: { ...plan, modules: [1] } }],
    ['plan without code', { ...tenant, plan: { ...plan, code: undefined } }],
    ['plan is a string', { ...tenant, plan: 'free' }],
    ['commerce is an array', { ...tenant, commerce: [] }],
  ])('rejects %s', (_name, value) => {
    expect(() => parseTenant(value)).toThrow()
  })
})

describe('parsePlans', () => {
  it('accepts a valid list', () => {
    expect(parsePlans([planItem])).toEqual([planItem])
  })

  it('maps a missing maxUsers to null', () => {
    expect(parsePlans([{ ...planItem, maxUsers: undefined }])[0]?.maxUsers).toBeNull()
  })

  it.each([
    ['not an array', {}],
    ['item is null', [null]],
    ['no sortOrder', [{ ...planItem, sortOrder: undefined }]],
    ['price is a string', [{ ...planItem, monthlyPrice: '29' }]],
    ['modules is not a list', [{ ...planItem, modules: 'crm' }]],
    ['no code', [{ ...planItem, code: undefined }]],
  ])('rejects %s', (_name, value) => {
    expect(() => parsePlans(value)).toThrow()
  })
})
