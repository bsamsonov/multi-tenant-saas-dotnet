import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  ApiError,
  apiFetch,
  ModuleNotInPlanError,
  MODULE_NOT_IN_PLAN,
  onTenantMismatch,
  onUnauthorized,
  postJson,
  SessionExpiredError,
  TENANT_MISMATCH,
  TenantMismatchError,
} from './http.ts'

const fetchMock = vi.fn<typeof fetch>()

beforeEach(() => {
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => {
  vi.unstubAllGlobals()
  fetchMock.mockReset()
})

function json(body: unknown, init: ResponseInit = {}, contentType = 'application/json') {
  return new Response(JSON.stringify(body), {
    ...init,
    headers: { 'Content-Type': contentType, ...init.headers },
  })
}

function lastCall() {
  const call = fetchMock.mock.calls.at(-1)
  if (!call) {
    throw new Error('fetch was not called')
  }

  const [url, init] = call
  return { url, init: init ?? {}, headers: new Headers(init?.headers) }
}

describe('apiFetch request', () => {
  it('sends the CSRF header, same-origin credentials and a JSON accept header', async () => {
    fetchMock.mockResolvedValue(json({ ok: true }))

    await apiFetch('/bff/user')

    const { url, init, headers } = lastCall()
    expect(url).toBe('/bff/user')
    expect(init.credentials).toBe('same-origin')
    expect(headers.get('X-CSRF')).toBe('1')
    expect(headers.get('Accept')).toBe('application/json')
  })

  it("merges the caller's headers but never lets them drop the CSRF header", async () => {
    fetchMock.mockResolvedValue(json({}))

    await apiFetch('/api/x', { tenant: 'bakery-a', headers: { Accept: 'text/csv', 'X-Other': 'a', 'X-CSRF': '0' } })

    const { headers } = lastCall()
    expect(headers.get('Accept')).toBe('text/csv')
    expect(headers.get('X-Other')).toBe('a')
    expect(headers.get('X-CSRF')).toBe('1')
  })

  it.each(['https://evil.example/api', 'http://localhost/api', '//evil.example/api', '/\\evil.example', 'api/relative', ''])(
    'rejects %j without calling the network',
    async (path) => {
      await expect(apiFetch(path)).rejects.toThrow(/same-origin/)
      expect(fetchMock).not.toHaveBeenCalled()
    },
  )

  it('posts a JSON body with the content type', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 204 }))

    await postJson('/bff/tenant', { tenant: 'bakery-a' })

    const { init, headers } = lastCall()
    expect(init.method).toBe('POST')
    expect(init.body).toBe('{"tenant":"bakery-a"}')
    expect(headers.get('Content-Type')).toBe('application/json')
    expect(headers.get('X-CSRF')).toBe('1')
  })
})

describe('apiFetch result', () => {
  it('parses a 2xx JSON body', async () => {
    fetchMock.mockResolvedValue(json({ id: 7 }))

    await expect(apiFetch<{ id: number }>('/api/x', { tenant: 'bakery-a' })).resolves.toEqual({ id: 7 })
  })

  it('returns undefined for 204', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 204 }))

    await expect(apiFetch('/bff/tenant', { method: 'POST' })).resolves.toBeUndefined()
  })

  it('maps 401 to SessionExpiredError and tells the listeners', async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 401 }))
    const listener = vi.fn()
    const stop = onUnauthorized(listener)

    await expect(apiFetch('/api/x', { tenant: 'bakery-a' })).rejects.toBeInstanceOf(SessionExpiredError)
    expect(listener).toHaveBeenCalledTimes(1)

    stop()
    await expect(apiFetch('/api/x', { tenant: 'bakery-a' })).rejects.toBeInstanceOf(SessionExpiredError)
    expect(listener).toHaveBeenCalledTimes(1)
  })

  it('maps 403 module-not-in-plan to ModuleNotInPlanError with every field', async () => {
    fetchMock.mockResolvedValue(
      json(
        {
          type: MODULE_NOT_IN_PLAN,
          title: 'Module not in plan',
          status: 403,
          module: 'inventory',
          currentPlan: 'free',
          upgradeTo: 'growth',
          upgradeUrl: '/api/platform/subscription',
        },
        { status: 403 },
        'application/problem+json; charset=utf-8',
      ),
    )

    const error = await apiFetch('/api/inventory', { tenant: 'bakery-a' }).catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ModuleNotInPlanError)
    expect(error).toBeInstanceOf(ApiError)
    const denied = error as ModuleNotInPlanError
    expect(denied.status).toBe(403)
    expect(denied.module).toBe('inventory')
    expect(denied.currentPlan).toBe('free')
    expect(denied.upgradeTo).toBe('growth')
    expect(denied.upgradeUrl).toBe('/api/platform/subscription')
    expect(denied.message).toBe('Module not in plan')
  })

  it('accepts a missing upgrade target (the plan catalog was unavailable)', async () => {
    fetchMock.mockResolvedValue(
      json(
        { type: MODULE_NOT_IN_PLAN, module: 'reports', currentPlan: 'pro', upgradeTo: null, upgradeUrl: '/api/platform/subscription' },
        { status: 403 },
        'application/problem+json',
      ),
    )

    const error = (await apiFetch('/api/reports', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as ModuleNotInPlanError

    expect(error).toBeInstanceOf(ModuleNotInPlanError)
    expect(error.upgradeTo).toBeNull()
  })

  it.each([
    ['module is not a string', { module: 42, currentPlan: 'free', upgradeTo: 'growth', upgradeUrl: '/u' }],
    ['upgradeUrl is missing', { module: 'crm', currentPlan: 'free', upgradeTo: 'growth' }],
    ['currentPlan is an object', { module: 'crm', currentPlan: {}, upgradeTo: 'growth', upgradeUrl: '/u' }],
    ['upgradeTo is a number', { module: 'crm', currentPlan: 'free', upgradeTo: 3, upgradeUrl: '/u' }],
  ])('treats a malformed module-not-in-plan problem as a plain ApiError (%s)', async (_name, fields) => {
    fetchMock.mockResolvedValue(
      json({ type: MODULE_NOT_IN_PLAN, title: 'Module not in plan', ...fields }, { status: 403 }, 'application/problem+json'),
    )

    const error = await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ApiError)
    expect(error).not.toBeInstanceOf(ModuleNotInPlanError)
    expect((error as ApiError).status).toBe(403)
  })

  it('keeps other 403 problems as ApiError with title and detail', async () => {
    fetchMock.mockResolvedValue(
      json(
        { type: 'about:blank', title: 'Tenant admin role required', detail: 'Ask an admin.', status: 403 },
        { status: 403 },
        'application/problem+json',
      ),
    )

    const error = (await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as ApiError

    expect(error).toBeInstanceOf(ApiError)
    expect(error).not.toBeInstanceOf(ModuleNotInPlanError)
    expect(error.status).toBe(403)
    expect(error.message).toBe('Tenant admin role required')
    expect(error.detail).toBe('Ask an admin.')
    expect(error.problem?.type).toBe('about:blank')
  })

  it('ignores a module-not-in-plan body that is not problem+json', async () => {
    fetchMock.mockResolvedValue(json({ type: MODULE_NOT_IN_PLAN, module: 'crm' }, { status: 403 }))

    const error = await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ApiError)
    expect(error).not.toBeInstanceOf(ModuleNotInPlanError)
    expect((error as ApiError).problem).toBeUndefined()
  })

  it('maps 500 with a plain body to ApiError with a generic message', async () => {
    fetchMock.mockResolvedValue(new Response('boom', { status: 500, headers: { 'Content-Type': 'text/plain' } }))

    const error = (await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as ApiError

    expect(error).toBeInstanceOf(ApiError)
    expect(error.status).toBe(500)
    expect(error.problem).toBeUndefined()
    expect(error.message).toBe('Request failed with status 500.')
  })

  it('survives a problem+json body that is not JSON', async () => {
    fetchMock.mockResolvedValue(new Response('not json', { status: 502, headers: { 'Content-Type': 'application/problem+json' } }))

    const error = (await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as ApiError

    expect(error).toBeInstanceOf(ApiError)
    expect(error.status).toBe(502)
  })
})

describe('apiFetch tenant option', () => {
  it('sends X-OneBiz-Tenant for a slug', async () => {
    fetchMock.mockResolvedValue(json({}))

    await apiFetch('/api/platform/tenant', { tenant: 'bakery-a' })

    expect(lastCall().headers.get('X-OneBiz-Tenant')).toBe('bakery-a')
  })

  it('sends no header for an explicit null, and never passes the option on to fetch', async () => {
    fetchMock.mockResolvedValue(json({}))

    await apiFetch('/api/platform/plans', { tenant: null })

    const { headers, init } = lastCall()
    expect(headers.has('X-OneBiz-Tenant')).toBe(false)
    expect(init).not.toHaveProperty('tenant')
  })

  it.each(['/api/platform/tenant', '/api', '/API/x', '/api?x=1', '/api/'])(
    'throws a programming error before fetch for %s without the option',
    async (path) => {
      await expect(apiFetch(path)).rejects.toThrow(/tenant option/)
      await expect(postJson(path, {})).rejects.toThrow(/tenant option/)

      expect(fetchMock).not.toHaveBeenCalled()
    },
  )

  it.each(['/bff/user', '/apiary', '/apps/commerce/app/orders/o1'])('does not ask for it on %s', async (path) => {
    fetchMock.mockResolvedValue(json({}))

    await apiFetch(path)

    expect(fetchMock).toHaveBeenCalledTimes(1)
  })
})

describe('tenant-mismatch 409', () => {
  const mismatch = (body: Record<string, unknown> = {}) =>
    json(
      { type: TENANT_MISMATCH, title: 'The selected tenant has changed', status: 409, expectedTenant: 'bakery-a', currentTenant: 'bakery-b', ...body },
      { status: 409 },
      'application/problem+json',
    )

  it('becomes a TenantMismatchError (still an ApiError) with both tenants', async () => {
    fetchMock.mockResolvedValue(mismatch())

    const error = (await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as TenantMismatchError

    expect(error).toBeInstanceOf(TenantMismatchError)
    expect(error).toBeInstanceOf(ApiError)
    expect(error.status).toBe(409)
    expect(error.expectedTenant).toBe('bakery-a')
    expect(error.currentTenant).toBe('bakery-b')
  })

  it('reads a null current tenant (none selected)', async () => {
    fetchMock.mockResolvedValue(mismatch({ currentTenant: null }))

    const error = (await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e)) as TenantMismatchError

    expect(error.currentTenant).toBeNull()
  })

  it('notifies the listeners before it rejects, and stops after unsubscribing', async () => {
    fetchMock.mockResolvedValue(mismatch())
    const seen: string[] = []
    const stop = onTenantMismatch((error) => seen.push(`listener:${error.currentTenant}`))

    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => seen.push('rejected'))
    stop()
    await apiFetch('/api/x', { tenant: 'bakery-a' }).catch(() => seen.push('rejected again'))

    expect(seen).toEqual(['listener:bakery-b', 'rejected', 'rejected again'])
  })

  it('leaves every other 409 a plain ApiError without notifying anyone', async () => {
    const listener = vi.fn()
    const stop = onTenantMismatch(listener)
    fetchMock.mockResolvedValueOnce(json({ title: 'Already on this plan' }, { status: 409 }, 'application/problem+json'))
    fetchMock.mockResolvedValueOnce(json({ title: 'x' }, { status: 409 }))
    fetchMock.mockResolvedValueOnce(json({ type: TENANT_MISMATCH }, { status: 403 }, 'application/problem+json'))

    const errors = [
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e),
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e),
      await apiFetch('/api/x', { tenant: 'bakery-a' }).catch((e: unknown) => e),
    ]
    stop()

    for (const error of errors) {
      expect(error).toBeInstanceOf(ApiError)
      expect(error).not.toBeInstanceOf(TenantMismatchError)
    }

    expect(listener).not.toHaveBeenCalled()
  })
})
