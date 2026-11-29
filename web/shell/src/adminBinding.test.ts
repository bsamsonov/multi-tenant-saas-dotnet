// Step 6.6: the script the gateway injects into every Medusa admin document
// (src/OneBiz.Gateway/Commerce/admin-tenant-binding.js), run here with stubbed browser objects.
// The shell's tsconfig has no Node types (types: ["vite/client"]), so the file is read with Vite's `?raw` import, which
// reads the same file (outside web/shell) as a string and type-checks without touching the config.
import { describe, expect, it, vi } from 'vitest'
import TEMPLATE from '../../../src/OneBiz.Gateway/Commerce/admin-tenant-binding.js?raw'

const HEADER = 'X-OneBiz-Admin-Tenant'
const KEY = 'onebiz.admin-tenant'

/** What the gateway does: the values are JSON strings. */
function scriptFor(tenant: string): string {
  return TEMPLATE.replace('__TENANT__', JSON.stringify(tenant)).replace('__HEADER__', JSON.stringify(HEADER))
}

interface Stubs {
  readonly location: { href: string; search: string; pathname: string; hash: string; origin: string; replace: ReturnType<typeof vi.fn> }
  readonly history: { state: unknown; replaceState: ReturnType<typeof vi.fn> }
  readonly storage: Map<string, string>
  readonly sessionStorage: Pick<Storage, 'getItem' | 'setItem'>
  readonly window: { fetch: ReturnType<typeof vi.fn>; stop: ReturnType<typeof vi.fn> }
  readonly originalFetch: ReturnType<typeof vi.fn>
}

interface Setup {
  readonly url: string
  readonly stored?: string
  readonly storageThrows?: boolean
  readonly noStop?: boolean
}

function run(tenant: string, { url, stored, storageThrows = false, noStop = false }: Setup): Stubs {
  const parsed = new URL(url)
  const location = {
    href: parsed.href,
    search: parsed.search,
    pathname: parsed.pathname,
    hash: parsed.hash,
    origin: parsed.origin,
    replace: vi.fn(),
  }
  const history = { state: { from: 'test' } as unknown, replaceState: vi.fn() }
  const storage = new Map<string, string>()
  if (stored !== undefined) {
    storage.set(KEY, stored)
  }

  const sessionStorage = storageThrows
    ? {
        getItem: () => {
          throw new DOMException('denied', 'SecurityError')
        },
        setItem: () => {
          throw new DOMException('denied', 'SecurityError')
        },
      }
    : { getItem: (k: string) => storage.get(k) ?? null, setItem: (k: string, v: string) => void storage.set(k, v) }
  const originalFetch = vi.fn(async () => new Response('{}'))
  const window = { fetch: originalFetch, stop: vi.fn() }
  const fakeWindow = noStop ? { fetch: originalFetch } : window
  new Function('window', 'location', 'history', 'sessionStorage', 'Request', 'Headers', 'URL', scriptFor(tenant))(
    fakeWindow,
    location,
    history,
    sessionStorage,
    Request,
    Headers,
    URL,
  )
  return { location, history, storage, sessionStorage, window: fakeWindow as Stubs['window'], originalFetch: originalFetch as Stubs['originalFetch'] }
}

/** The page's `window.fetch` after the script ran (a wrapper, or the untouched original). */
function pageFetch(stubs: Stubs): typeof fetch {
  return stubs.window.fetch as unknown as typeof fetch
}

const ADMIN = 'https://localhost:7008/apps/commerce/app/orders/ord_1'

describe('the binding script template', () => {
  it('contains the placeholders the gateway fills in and no script end tag', () => {
    expect(TEMPLATE).toContain('__TENANT__')
    expect(TEMPLATE).toContain('__HEADER__')
    expect(TEMPLATE.toLowerCase()).not.toContain('</script')
  })
})

describe('a document opened with onebiz-tenant', () => {
  it('stores the tenant and removes the parameter, keeping path, other parameters and hash', () => {
    const s = run('bakery-a', { url: `${ADMIN}?tab=items&onebiz-tenant=bakery-a&x=%20y#details` })

    expect(s.storage.get(KEY)).toBe('bakery-a')
    expect(s.history.replaceState).toHaveBeenCalledTimes(1)
    expect(s.history.replaceState).toHaveBeenCalledWith(s.history.state, '', '/apps/commerce/app/orders/ord_1?tab=items&x=%20y#details')
    expect(s.location.replace).not.toHaveBeenCalled()
  })

  it('leaves a clean URL when the parameter was the only one', () => {
    const s = run('bakery-a', { url: 'https://localhost:7008/apps/commerce/app/?onebiz-tenant=bakery-a' })

    expect(s.history.replaceState).toHaveBeenCalledWith(s.history.state, '', '/apps/commerce/app/')
  })

  it('overwrites what the tab remembered: a new launch is the user choosing this tenant', () => {
    const s = run('bakery-b', { url: `${ADMIN}?onebiz-tenant=bakery-b`, stored: 'bakery-a' })

    expect(s.storage.get(KEY)).toBe('bakery-b')
    expect(s.location.replace).not.toHaveBeenCalled()
  })

  it('still installs the fetch wrapper', async () => {
    const s = run('bakery-a', { url: `${ADMIN}?onebiz-tenant=bakery-a` })

    await pageFetch(s)('/apps/commerce/admin/products')

    const init = s.originalFetch.mock.calls[0]![1] as RequestInit
    expect(new Headers(init.headers).get(HEADER)).toBe('bakery-a')
  })

  it('strips the parameter even when the storage is unavailable', () => {
    const s = run('bakery-a', { url: `${ADMIN}?onebiz-tenant=bakery-a&a=1`, storageThrows: true })

    expect(s.history.replaceState).toHaveBeenCalledWith(s.history.state, '', '/apps/commerce/app/orders/ord_1?a=1')
  })
})

describe('a reload without the parameter', () => {
  it('keeps the tab on its tenant when the remembered one is the document\'s', () => {
    const s = run('bakery-a', { url: ADMIN, stored: 'bakery-a' })

    expect(s.location.replace).not.toHaveBeenCalled()
    expect(s.history.replaceState).not.toHaveBeenCalled()
    expect(s.window.fetch).not.toBe(s.originalFetch)
  })

  it('remembers the tenant of the first document of a tab', () => {
    const s = run('bakery-a', { url: ADMIN })

    expect(s.storage.get(KEY)).toBe('bakery-a')
    expect(s.location.replace).not.toHaveBeenCalled()
  })

  it('adds the headers to same-origin admin and auth calls, and to nothing else', async () => {
    const s = run('bakery-a', { url: ADMIN, stored: 'bakery-a' })
    const page = pageFetch(s)
    const sent = (i: number) => new Headers((s.originalFetch.mock.calls[i]![1] as RequestInit | undefined)?.headers)

    await page('/apps/commerce/admin/products?limit=10')
    await page('https://localhost:7008/apps/commerce/auth/session', { method: 'DELETE', headers: { 'X-Other': '1' } })
    await page(new Request('https://localhost:7008/apps/commerce/admin/orders', { headers: { 'X-Req': '2' } }))
    await page('/apps/commerce/app/assets/x.js')
    await page('/apps/commerce/store/products')
    await page('https://evil.example/apps/commerce/admin/products')

    expect(sent(0).get(HEADER)).toBe('bakery-a')
    expect(sent(1).get(HEADER)).toBe('bakery-a')
    expect(sent(1).get('X-Other')).toBe('1')
    expect(sent(2).get(HEADER)).toBe('bakery-a')
    expect(sent(2).get('X-Req')).toBe('2')
    for (const i of [3, 4, 5]) {
      expect(sent(i).get(HEADER)).toBeNull()
    }
  })
})

describe('a later document of the tab bound to another tenant', () => {
  it('relaunches with the remembered tenant, so the gateway can answer 409, and installs no wrapper', () => {
    const s = run('bakery-b', { url: `${ADMIN}?tab=items#details`, stored: 'bakery-a' })

    expect(s.window.stop).toHaveBeenCalledTimes(1)
    expect(s.location.replace).toHaveBeenCalledTimes(1)
    expect(s.location.replace).toHaveBeenCalledWith('/apps/commerce/app/orders/ord_1?tab=items&onebiz-tenant=bakery-a#details')
    expect(s.window.fetch).toBe(s.originalFetch)
    expect(s.storage.get(KEY)).toBe('bakery-a')
  })

  it('relaunches a URL without a query', () => {
    const s = run('bakery-b', { url: 'https://localhost:7008/apps/commerce/app/', stored: 'bakery-a' })

    expect(s.location.replace).toHaveBeenCalledWith('/apps/commerce/app/?onebiz-tenant=bakery-a')
  })

  it('escapes the remembered value it puts into the URL', () => {
    const s = run('bakery-b', { url: ADMIN, stored: 'a&b=c#d' })

    expect(s.location.replace).toHaveBeenCalledWith('/apps/commerce/app/orders/ord_1?onebiz-tenant=a%26b%3Dc%23d')
  })

  it('also relaunches when the browser has no window.stop', () => {
    const s = run('bakery-b', { url: ADMIN, stored: 'bakery-a', noStop: true })

    expect(s.location.replace).toHaveBeenCalledWith('/apps/commerce/app/orders/ord_1?onebiz-tenant=bakery-a')
  })
})

describe('when the storage is unavailable', () => {
  it('behaves as before: the wrapper is installed and nothing is relaunched', async () => {
    const s = run('bakery-a', { url: ADMIN, storageThrows: true })

    expect(s.location.replace).not.toHaveBeenCalled()
    await pageFetch(s)('/apps/commerce/admin/products')
    const init = s.originalFetch.mock.calls[0]![1] as RequestInit
    expect(new Headers(init.headers).get(HEADER)).toBe('bakery-a')
  })
})
