import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Static build only: no CDN, no inline scripts (CSP script-src 'self'), assets hashed for immutable caching.
export default defineConfig({
  plugins: [react()],
  build: {
    target: 'es2022',
    assetsInlineLimit: 0,
    modulePreload: { polyfill: false },
    rollupOptions: {
      output: {
        manualChunks: { react: ['react', 'react-dom', 'react-router'], aria: ['react-aria-components'] },
      },
    },
  },
  server: { proxy: { '/api': 'http://127.0.0.1:5080' } },
});
