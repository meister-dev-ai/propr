// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

async function mockRequest(page: Page, path: string) {
  expect(await page.evaluate(async (target) => (await fetch(target, { method: 'POST' })).status, path)).toBe(200)
}

async function screenshots(page: Page, name: string) {
  for (const width of [1600, 1280, 760]) {
    await page.setViewportSize({ width, height: 1000 })
    await page.mouse.move(0, 0)
    await page.screenshot({ path: `${SCREENSHOTS}/${name}-${width}.png` })
  }
  await page.setViewportSize({ width: 1600, height: 1000 })
}

const row = (page: Page, name: string): Locator => page.locator(`[data-testid="ai-definition-row"][data-name="${name}"]`)
const editor = (page: Page): Locator => page.getByTestId('ai-definition-editor')

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the definitions of the mock installation.')
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('a tenant administrator writes an instruction, settles a conflict and goes back to the first version', async ({ page }) => {
  test.slow()
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.goto('/tenants/tenant-1?section=chat-agents')
  await expect(row(page, 'Tone')).toBeVisible()
  await screenshots(page, 'definitions-tenant')

  await page.getByTestId('ai-definition-add-instruction').click()
  await page.getByTestId('ai-definition-name').fill('Reviews')
  await page.getByTestId('ai-definition-text').fill('Name the pull request in the first sentence.')
  await page.getByTestId('ai-definition-save').click()
  await expect(editor(page)).toBeHidden()
  await row(page, 'Reviews').getByTestId('ai-definition-up').click()
  await expect(page.getByTestId('ai-definitions-instruction').getByTestId('ai-definition-row').first()).toHaveAttribute('data-name', 'Reviews')

  await row(page, 'Tone').getByTestId('ai-definition-open').click()
  await page.getByTestId('ai-definition-text').fill('Answer in two sentences.')
  await mockRequest(page, '/api/__mock/ai-definitions/change?name=Tone')
  await page.getByTestId('ai-definition-save').click()
  await expect(page.getByTestId('ai-definition-conflict')).toBeVisible()
  await screenshots(page, 'definitions-conflict')
  await page.getByTestId('ai-definition-keep-draft').click()
  await page.getByTestId('ai-definition-save').click()
  await expect(editor(page)).toBeHidden()

  await row(page, 'Tone').getByTestId('ai-definition-open').click()
  await page.getByTestId('ai-definition-versions').click()
  await expect(page.getByTestId('ai-definition-version')).toHaveCount(3)
  await page.getByTestId('ai-definition-version').last().getByTestId('ai-definition-read-version').click()
  await expect(page.getByTestId('ai-definition-reading')).toContainText('Version 1 is shown.')
  await screenshots(page, 'definitions-version')
  await page.getByTestId('ai-definition-restore').click()
  await page.getByTestId('ai-definition-save').click()
  await expect(editor(page)).toBeHidden()

  // The mock stores the definitions for the session, so a reload shows the saved text.
  await page.reload()
  await row(page, 'Tone').getByTestId('ai-definition-open').click()
  await expect(page.getByTestId('ai-definition-text')).toHaveValue(/^Answer in short sentences\./)
  expect(pageErrors).toEqual([])
})

test('a client administrator switches a skill of the tenant off and adds a skill and an agent', async ({ page }) => {
  test.slow()
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.goto('/1?tab=chat-agents')
  await expect(page.getByTestId('client-chat-agents-disabled')).toBeVisible()
  await expect(row(page, 'Tone').getByTestId('ai-definition-fixed')).toHaveText('Applies to every client')
  await row(page, 'Assess a database migration').getByTestId('ai-definition-use').uncheck()
  await expect(row(page, 'Assess a database migration').getByTestId('ai-definition-use')).not.toBeChecked()

  await page.getByTestId('ai-definition-add-skill').click()
  await page.getByTestId('ai-definition-name').fill('Release notes')
  await page.getByTestId('ai-definition-text').fill('Write one line for each pull request. Follow template.md.')
  await expect(page.getByTestId('ai-definition-missing')).toHaveText('Enter a description. The model selects a skill by its description.')
  await page.getByTestId('ai-definition-description').fill('Writes release notes for merged pull requests.')
  await page.getByTestId('ai-definition-file-add').click()
  await page.getByTestId('ai-definition-file-path').fill('template.md')
  await page.getByTestId('ai-definition-file-text').fill('- Title (number)')
  await screenshots(page, 'definitions-skill')
  await page.getByTestId('ai-definition-save').click()
  await expect(editor(page)).toBeHidden()

  await page.getByTestId('ai-definition-add-agent').click()
  await page.getByTestId('ai-definition-name').fill('Release manager')
  await page.getByTestId('ai-agent-tools-repositories').uncheck()
  await page.getByTestId('ai-agent-skills-selected').check()
  await page.locator('[data-testid="ai-agent-skill"][data-name="Release notes"]').check()
  await screenshots(page, 'definitions-agent')
  await page.getByTestId('ai-definition-save').click()
  await expect(row(page, 'Release manager')).toBeVisible()
  await screenshots(page, 'definitions-client')

  // Escape does not drop a text that is not saved.
  await row(page, 'Release notes').getByTestId('ai-definition-open').click()
  await page.getByTestId('ai-definition-text').fill('Another text')
  await page.keyboard.press('Escape')
  const question = page.getByRole('alertdialog')
  await expect(question).toContainText('drop the changes that are not saved')
  await question.getByRole('button', { name: 'Keep editing' }).click()
  await expect(page.getByTestId('ai-definition-text')).toHaveValue('Another text')
  await page.getByTestId('ai-definition-cancel').click()
  await question.getByRole('button', { name: 'Drop changes' }).click()
  await expect(editor(page)).toBeHidden()

  // Another client of the tenant keeps the skill, and does not see the definitions of this one.
  await page.goto('/2?tab=chat-agents')
  await expect(row(page, 'Assess a database migration').getByTestId('ai-definition-use')).toBeChecked()
  await expect(row(page, 'Release notes')).toHaveCount(0)
  expect(pageErrors).toEqual([])
})

test('a license without agents leaves out the agents and nothing else', async ({ page }) => {
  await login(page)
  await mockRequest(page, '/api/__mock/ai-definitions/agents-license?enabled=false')
  await page.reload()
  await page.goto('/tenants/tenant-1?section=chat-agents')
  await expect(page.getByTestId('ai-definition-add-skill')).toBeEnabled()
  await expect(page.getByTestId('ai-definitions-agent')).toHaveCount(0)
})
