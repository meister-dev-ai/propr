// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { globalIgnores } from 'eslint/config'
import { defineConfigWithVueTs, vueTsConfigs } from '@vue/eslint-config-typescript'
import pluginVue from 'eslint-plugin-vue'
import pluginVitest from '@vitest/eslint-plugin'

// The violations that existed when ESLint was introduced are listed in eslint-suppressions.json. ESLint reports only
// violations beyond that list, and `npm run lint:js -- --prune-suppressions` removes entries that were fixed.
export default defineConfigWithVueTs(
  {
    name: 'app/files-to-lint',
    files: ['**/*.{ts,mts,tsx,vue}'],
  },

  // The API types are generated from openapi.json.
  globalIgnores(['**/dist/**', '**/coverage/**', 'src/types/index.ts', 'public/mockServiceWorker.js', 'playwright-report/**', 'test-results/**']),

  pluginVue.configs['flat/essential'],
  vueTsConfigs.recommended,

  {
    ...pluginVitest.configs.recommended,
    files: ['src/**/__tests__/*', 'src/**/*.spec.ts', 'tests/**/*.spec.ts'],
    ignores: ['tests/e2e/**'],
  },
)
