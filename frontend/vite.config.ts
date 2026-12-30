import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

const pagePolicy = "default-src 'self'; base-uri 'none'; object-src 'none'; form-action 'none'; img-src 'self' data:; style-src 'self' 'unsafe-inline'"
const securityHeaders = {
  'Content-Security-Policy': `${pagePolicy}; frame-ancestors 'none'`,
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'strict-origin-when-cross-origin',
  'Permissions-Policy': 'camera=(), microphone=(), geolocation=()',
  'Strict-Transport-Security': 'max-age=31536000',
}

export default defineConfig({
  plugins: [
    react(),
    {
      name: 'static-security-headers',
      apply: 'build',
      generateBundle() {
        const fields = Object.entries(securityHeaders).map(([name, value]) => `  ${name}: ${value}`)
        this.emitFile({ type: 'asset', fileName: '_headers', source: ['/*', ...fields, ''].join('\n') })
      },
      transformIndexHtml: {
        order: 'post',
        handler: () => [{
          tag: 'meta',
          attrs: {
            'http-equiv': 'Content-Security-Policy',
            content: pagePolicy,
          },
          injectTo: 'head-prepend',
        }],
      },
    },
  ],
  preview: { headers: securityHeaders },
  build: {
    rollupOptions: {
      output: {
        manualChunks: { zrender: ['zrender'] },
      },
    },
  },
})
