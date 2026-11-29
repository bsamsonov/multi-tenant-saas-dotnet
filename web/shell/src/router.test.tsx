import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppLink } from './components/AppLink.tsx'
import { currentPath, navigate, normalizePath, usePath } from './router.ts'

function Probe() {
  return <p data-testid="path">{usePath()}</p>
}

beforeEach(() => window.history.replaceState(null, '', '/'))
afterEach(() => window.history.replaceState(null, '', '/'))

describe('normalizePath', () => {
  it.each([
    ['/', '/'],
    ['', '/'],
    ['/crm', '/crm'],
    ['/crm/', '/crm'],
    ['/crm//', '/crm'],
  ])('%s -> %s', (input, expected) => {
    expect(normalizePath(input)).toBe(expected)
  })
})

describe('navigate', () => {
  it('pushes the path to the history and notifies subscribers', () => {
    render(<Probe />)
    const before = window.history.length

    act(() => navigate('/crm'))

    expect(window.location.pathname).toBe('/crm')
    expect(window.history.length).toBe(before + 1)
    expect(screen.getByTestId('path')).toHaveTextContent('/crm')
  })

  it('does not push the same path twice', () => {
    act(() => navigate('/crm'))
    const length = window.history.length

    act(() => navigate('/crm'))

    expect(window.history.length).toBe(length)
  })

  it('follows popstate', () => {
    render(<Probe />)
    act(() => navigate('/crm'))

    act(() => {
      window.history.replaceState(null, '', '/website')
      window.dispatchEvent(new PopStateEvent('popstate'))
    })

    expect(screen.getByTestId('path')).toHaveTextContent('/website')
  })

  it('treats a trailing slash as the same path', () => {
    window.history.replaceState(null, '', '/crm/')
    expect(currentPath()).toBe('/crm')
  })
})

describe('AppLink', () => {
  function setup(props: { target?: string } = {}) {
    render(
      <>
        <Probe />
        <AppLink href="/crm" {...props}>
          Customers
        </AppLink>
      </>,
    )
    return screen.getByRole('link', { name: 'Customers' })
  }

  it('navigates inside the shell on a plain primary click', () => {
    const link = setup()

    const notPrevented = fireEvent.click(link)

    expect(notPrevented).toBe(false)
    expect(screen.getByTestId('path')).toHaveTextContent('/crm')
  })

  it.each([
    ['ctrl', { ctrlKey: true }],
    ['meta', { metaKey: true }],
    ['shift', { shiftKey: true }],
    ['alt', { altKey: true }],
    ['middle button', { button: 1 }],
  ])('leaves a %s click to the browser', (_name, init) => {
    const link = setup()

    const notPrevented = fireEvent.click(link, init)

    expect(notPrevented).toBe(true)
    expect(screen.getByTestId('path')).toHaveTextContent('/')
  })

  it('leaves a link with a target to the browser', () => {
    const link = setup({ target: '_blank' })

    expect(fireEvent.click(link)).toBe(true)
    expect(screen.getByTestId('path')).toHaveTextContent('/')
  })

  it('does nothing extra when the caller already handled the click', () => {
    const onClick = vi.fn((e: { preventDefault(): void }) => e.preventDefault())
    render(
      <>
        <Probe />
        <AppLink href="/crm" onClick={onClick}>
          Customers
        </AppLink>
      </>,
    )

    fireEvent.click(screen.getByRole('link', { name: 'Customers' }))

    expect(onClick).toHaveBeenCalled()
    expect(screen.getByTestId('path')).toHaveTextContent('/')
  })
})
