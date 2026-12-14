// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { loadEnv } from 'vite'
import vue from '@vitejs/plugin-vue'
import vuetify from 'vite-plugin-vuetify'
import path from 'node:path'
// defineConfig from vitest/config augments Vite's UserConfig with the `test` key.
import { defineConfig, configDefaults } from 'vitest/config'

function parseAllowedHosts(value?: string): string[] {
  return (value ?? '')
    .split(',')
    .map((entry) => entry.trim())
    .filter((entry) => entry.length > 0)
}

export function rewriteApiProxyPath(requestPath: string): string {
  return requestPath.replace(/^\/api/, '')
}

export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), '')
  const allowedHosts = parseAllowedHosts(env.VITE_DEV_ALLOWED_HOSTS)

  return {
    plugins: [
      vue(),
      vuetify({ autoImport: true }),
    ],
    base: '/',
    optimizeDeps: {
      // vite-plugin-vuetify adds the import of a Vuetify component while it compiles the template that uses the
      // component, so the dependency scan at the start of the dev server does not find these imports. Every view is
      // loaded lazily, so without this list Vite finds such an import only when a view uses the component for the first
      // time. Vite then optimizes the dependencies again and reloads every open page, and the import of that view fails,
      // so a navigation into it ends on the page where it started. The dev server therefore optimizes every Vuetify
      // component at the start. The two libraries of the skill import are listed for the same reason: The editor loads
      // them with the first import, and a reload would drop the text of the editor.
      include: ['vuetify/components/*', 'fflate', 'yaml'],
    },
    resolve: {
      alias: {
        '@': path.resolve(__dirname, './src'),
      },
    },
    server: {
      port: 5173,
      allowedHosts: allowedHosts.length > 0 ? allowedHosts : undefined,
      proxy: {
        '/api': {
          target: 'http://localhost:8080',
          changeOrigin: true,
          rewrite: rewriteApiProxyPath,
        },
      },
    },
    build: {
      outDir: 'dist',
      target: 'esnext',
      rollupOptions: {
        output: {
          // Rolldown (Vite 8) requires manualChunks as a function; object form was removed.
          manualChunks: (id) => {
            if (/[\\/]node_modules[\\/](vue|vue-router)[\\/]/.test(id)) {
              return 'vue-core'
            }
          },
        },
      },
    },
    test: {
      environment: 'jsdom',
      globals: true,
      setupFiles: ['tests/setup.ts'],
      // The pre-commit hook runs this suite next to the backend test suites. Under that load, single view
      // tests took more than 15 seconds, although each one passes within a few seconds when it runs alone.
      // The timeout is therefore 60 seconds.
      testTimeout: 60000,
      exclude: [...configDefaults.exclude, 'tests/e2e/**'],
      server: {
        deps: {
          inline: ['vuetify'],
        },
      },
      env: {
        VITE_API_BASE_URL: 'http://localhost/api',
      },
      coverage: {
        provider: 'v8',
        reporter: ['text', 'json', 'html'],
        // Without an include list, the report lists only the modules a test imports, and the coverage check of the
        // changed lines does not count a changed module that no test imports.
        include: ['src/**/*.{ts,vue}'],
        exclude: ['src/types/index.ts', 'src/mocks/**', 'src/**/*.d.ts', 'src/**/__tests__/**', 'src/**/*.spec.ts'],
      },
    },
  }
})
