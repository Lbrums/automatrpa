import { defineConfig } from 'vitest/config';

// Static build served by the core on the same origin as the API (ADR-008). Nothing is inlined into
// index.html and no asset becomes a data: URI, so the reference CSP (script-src 'self', img-src 'self' blob:,
// font-src 'self') holds without 'unsafe-inline'.
export default defineConfig({
  base: '/',
  oxc: {
    jsx: { runtime: 'automatic' },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    assetsInlineLimit: 0,
    sourcemap: false,
    modulePreload: { polyfill: false },
    target: 'es2022',
    // The budget that matters is the compressed one of ADR-008 (300 KB), checked by scripts/check-dist.mjs.
    chunkSizeWarningLimit: 1024,
    rollupOptions: {
      onwarn(warning, warn) {
        // "use client" directives of React libraries mean nothing in a client-only bundle.
        if (warning.code === 'MODULE_LEVEL_DIRECTIVE') return;
        warn(warning);
      },
    },
  },
  server: {
    // Development only: forward the API to a core running locally (same origin seen by the browser).
    proxy: {
      '/api': { target: 'https://localhost:5001', changeOrigin: false, secure: false },
    },
  },
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.{ts,tsx}', 'tests/**/*.test.{ts,tsx}'],
    setupFiles: ['tests/setup.ts'],
    restoreMocks: true,
  },
});
