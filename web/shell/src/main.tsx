import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.tsx'
import { SessionProvider } from './session/SessionProvider.tsx'
import { TenantProvider } from './tenant/TenantProvider.tsx'

const container = document.getElementById('root')
if (!container) {
  throw new Error('Missing #root element: index.html must contain <div id="root"></div>.')
}

createRoot(container).render(
  <StrictMode>
    <SessionProvider>
      <TenantProvider>
        <App />
      </TenantProvider>
    </SessionProvider>
  </StrictMode>,
)
