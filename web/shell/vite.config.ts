/// <reference types="vitest/config" />
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// Only for `npm run dev` / `npm run preview` (standalone layout work, no BFF): PORT picks the port, the default is Vite's own (5173).
// Under Aspire the gateway serves the production build instead (`npm run watch`).
const port = process.env.PORT ? Number(process.env.PORT) : undefined

export default defineConfig({
  plugins: [react()],
  server: { host: 'localhost', port, strictPort: true },
  preview: { host: 'localhost', port, strictPort: true },
  // The gateway serves dist/ under a CSP without 'unsafe-inline': the build must not inline scripts or styles into index.html.
  // The default module-preload polyfill lives in the entry chunk, so build.modulePreload stays at its default.
  base: '/',
  build: { outDir: 'dist', assetsDir: 'assets', sourcemap: false },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test-setup.ts'],
    restoreMocks: true,
  },
})
