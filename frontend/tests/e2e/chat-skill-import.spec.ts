// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mkdir, readFile, writeFile } from 'node:fs/promises'
import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'
const SKILL = '---\nname: release-notes\ndescription: Writes release notes for merged pull requests.\nlicense: MIT\n---\n\nWrite one line for each pull request. Follow docs/template.md.\n'

async function openClientPage(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await page.goto('/1?tab=chat-agents')
  await page.getByTestId('ai-definition-add-skill').click()
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the definitions of the mock installation.')
  test.slow()
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('an administrator imports the folder of a skill, saves it, and imports its download as a second skill', async ({ page }, testInfo) => {
  const folder = testInfo.outputPath('release-notes')
  await mkdir(`${folder}/docs`, { recursive: true })
  await writeFile(`${folder}/SKILL.md`, SKILL)
  await writeFile(`${folder}/docs/template.md`, '- Title (number)\n')
  await writeFile(`${folder}/logo.png`, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0, 1]))

  await openClientPage(page)
  await page.getByTestId('ai-skill-folder-input').setInputFiles(folder)
  await expect(page.getByTestId('ai-definition-name')).toHaveValue('release-notes')
  await expect(page.getByTestId('ai-definition-text')).toHaveValue('Write one line for each pull request. Follow docs/template.md.\n')
  await expect(page.getByTestId('ai-definition-file-path')).toHaveValue('docs/template.md')
  await expect(page.getByTestId('ai-skill-imported')).toContainText('These files were left out: logo.png.')
  await expect(page.getByTestId('ai-skill-imported')).toContainText('left them out: license.')
  await page.screenshot({ path: `${SCREENSHOTS}/skill-import-1600.png` })
  await page.setViewportSize({ width: 760, height: 1000 })
  await page.screenshot({ path: `${SCREENSHOTS}/skill-import-760.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.getByTestId('ai-definition-name').fill('Release notes')
  await page.getByTestId('ai-definition-save').click()
  await expect(page.getByTestId('ai-definition-editor')).toBeHidden()

  await page.locator('[data-testid="ai-definition-row"][data-name="Release notes"]').getByTestId('ai-definition-open').click()
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByTestId('ai-skill-export').click()])
  expect(download.suggestedFilename()).toBe('release-notes.zip')
  const archive = await readFile(await download.path())
  await page.getByTestId('ai-definition-cancel').click()

  await page.getByTestId('ai-definition-add-skill').click()
  await page.getByTestId('ai-skill-file-input').setInputFiles({ name: 'release-notes.zip', mimeType: 'application/zip', buffer: archive })
  await expect(page.getByTestId('ai-definition-name')).toHaveValue('Release notes')
  await expect(page.getByTestId('ai-definition-description')).toHaveValue('Writes release notes for merged pull requests.')
  await expect(page.getByTestId('ai-definition-text')).toHaveValue('Write one line for each pull request. Follow docs/template.md.\n')
  await expect(page.getByTestId('ai-definition-file-path')).toHaveValue('docs/template.md')
  await expect(page.getByTestId('ai-definition-file-text')).toHaveValue('- Title (number)\n')
  await expect(page.getByTestId('ai-skill-imported')).not.toContainText('left out')
})

test('the editor explains a file that holds no skill and keeps its text', async ({ page }) => {
  await openClientPage(page)
  await page.getByTestId('ai-definition-text').fill('My own text')
  await page.getByTestId('ai-skill-file-input').setInputFiles({ name: 'notes.zip', mimeType: 'application/zip', buffer: Buffer.from('no archive') })
  await expect(page.getByTestId('ai-skill-package-error')).toHaveText('The ZIP file could not be read. Select a ZIP file without a password.')
  await expect(page.getByTestId('ai-definition-text')).toHaveValue('My own text')

  await page.getByTestId('ai-skill-file-input').setInputFiles({ name: 'SKILL (1).md', mimeType: 'text/markdown', buffer: Buffer.from(SKILL) })
  await expect(page.getByTestId('ai-definition-name')).toHaveValue('release-notes')
  await expect(page.getByTestId('ai-skill-package-error')).toHaveCount(0)
})

test('an administrator downloads a skill of ProPR and cannot import into it', async ({ page }) => {
  await openClientPage(page)
  await page.getByTestId('ai-definition-cancel').click()
  await page.locator('[data-testid="ai-definition-row"][data-name="Prepare a review"]').getByTestId('ai-definition-open').click()
  await expect(page.getByTestId('ai-skill-import-file')).toHaveCount(0)
  await expect(page.getByTestId('ai-skill-import-folder')).toHaveCount(0)
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByTestId('ai-skill-export').click()])
  expect(download.suggestedFilename()).toBe('prepare-a-review.zip')
})
