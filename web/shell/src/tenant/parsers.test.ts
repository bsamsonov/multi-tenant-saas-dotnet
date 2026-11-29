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
    expect(parseTenant(tenant)).toEqual({ ...tenant, website: null })
  })

  it('takes the website links of the platform as they are', () => {
    const website = { url: 'https://bakery-a.dev.localhost:7010/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }

    expect(parseTenant({ ...tenant, website }).website).toEqual(website)
  })

  it.each([
    ['missing', undefined],
    ['null', null],
    ['a string', 'https://bakery-a.dev.localhost:7010/'],
    ['an array', []],
    ['without adminUrl', { url: 'https://bakery-a.dev.localhost:7010/' }],
    ['with a number url', { url: 1, adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with a plain http url', { url: 'http://bakery-a.dev.localhost:7010/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with a plain http admin url', { url: 'https://bakery-a.dev.localhost:7010/', adminUrl: 'http://bakery-a.dev.localhost:7010/admin' }],
    ['with a relative url', { url: '/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with a scheme-relative url', { url: '//evil.example/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with a script url', { url: 'https://bakery-a.dev.localhost:7010/', adminUrl: 'javascript:alert(1)' }],
    ['with a data url', { url: 'data:text/html,x', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with credentials', { url: 'https://user:pw@bakery-a.dev.localhost:7010/', adminUrl: 'https://bakery-a.dev.localhost:7010/admin' }],
    ['with a blank url', { url: '', adminUrl: '' }],
  ])('treats a website that is %s as not set up, without rejecting the tenant', (_name, website) => {
    expect(parseTenant({ ...tenant, website }).website).toBeNull()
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
