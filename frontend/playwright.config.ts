// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { defineConfig, devices } from '@playwright/test'

export default defineConfig({
  testDir: './tests/e2e',
  timeout: 30_000,
  expect: {
    timeout: 10_000,
  },
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 2 : 0,
  reporter: 'line',
  use: {
    baseURL: 'http://127.0.0.1:4173',
    trace: 'on-first-retry',
    video: 'off',
    screenshot: 'only-on-failure',
    channel: 'chrome'
  },
  projects: [
    {
      name: 'mock',
      testIgnore: ['**/mock-mode-parity.spec.ts'],
      use: {
        ...devices['Desktop Chrome'],
        channel: 'chrome',
      },
      webServer: {
        command: 'npm run mock -- --host 127.0.0.1 --port 4173',
        url: 'http://127.0.0.1:4173',
        reuseExistingServer: !process.env.CI,
        timeout: 120_000,
      },
    },
    {
      name: 'live',
      use: {
        ...devices['Desktop Chrome'],
        channel: 'chrome',
      },
      testIgnore: ['**/review-history.spec.ts', '**/admin-settings.spec.ts', '**/source-control-accounts.spec.ts', '**/pull-requests.spec.ts'],
      webServer: {
        command: 'npm run dev -- --host 127.0.0.1 --port 4173',
        url: 'http://127.0.0.1:4173',
        reuseExistingServer: !process.env.CI,
        timeout: 120_000,
        env: {
          PLAYWRIGHT_RUNTIME: 'live',
          VITE_API_BASE_URL: '/api',
        },
      },
    },
  ],
})
