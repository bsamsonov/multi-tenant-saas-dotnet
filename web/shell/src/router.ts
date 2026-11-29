// A minimal client router: the path is window.location.pathname, navigation is history.pushState.
import { useSyncExternalStore } from 'react'

const listeners = new Set<() => void>()

/** "/crm/" and "/crm" are the same page; the root stays "/". */
export function normalizePath(pathname: string): string {
  const trimmed = pathname.replace(/\/+$/, '')
  return trimmed === '' ? '/' : trimmed
}

export function currentPath(): string {
  return normalizePath(window.location.pathname)
}

function notify() {
  for (const listener of [...listeners]) {
    listener()
  }
}

export function navigate(path: string): void {
  if (path !== window.location.pathname) {
    window.history.pushState(null, '', path)
  }

  notify()
}

export function subscribe(listener: () => void): () => void {
  if (listeners.size === 0) {
    window.addEventListener('popstate', notify)
  }

  listeners.add(listener)
  return () => {
    listeners.delete(listener)
    if (listeners.size === 0) {
      window.removeEventListener('popstate', notify)
    }
  }
}

/** The current normalized path; re-renders on navigate() and on the browser's back/forward. */
export function usePath(): string {
  return useSyncExternalStore(subscribe, currentPath)
}
