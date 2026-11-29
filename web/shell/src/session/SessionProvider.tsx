import { createContext, useContext, useEffect, useState, useSyncExternalStore, type ReactNode } from 'react'
import { createSession, type Session, type SessionState } from './session.ts'

const SessionContext = createContext<Session | undefined>(undefined)

export function SessionProvider({ session, children }: { session?: Session; children: ReactNode }) {
  const [owned] = useState(() => session ?? createSession())

  useEffect(() => {
    const stop = owned.start()
    void owned.bootstrap()
    return stop
  }, [owned])

  return <SessionContext value={owned}>{children}</SessionContext>
}

/** The session object itself (reload, clearNotice, navigate), for event handlers and providers. */
export function useSessionApi(): Session {
  const session = useContext(SessionContext)
  if (!session) {
    throw new Error('useSessionApi must be used inside <SessionProvider>.')
  }

  return session
}

export function useSession(): SessionState {
  const session = useSessionApi()
  return useSyncExternalStore(session.subscribe, session.getState)
}
