// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'
const WIDTHS = [1600, 1280]
const NOT_IN_LICENSE = "This installation's license does not cover the AI chat. A license that includes it is required."

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

async function mockRequest(page: Page, path: string, method = 'POST', body?: unknown) {
  const status = await page.evaluate(async ([target, verb, payload]) => (await fetch(target, {
    method: verb,
    headers: { 'Content-Type': 'application/json' },
    body: payload === undefined ? undefined : JSON.stringify(payload),
  })).status, [path, method, body] as const)
  expect(status).toBe(200)
}

// The availability as the mock administrator reads it. The mock reads only the role from the token, so the spec builds
// one with the role of a platform administrator, who holds the role Client administrator in the mock client.
async function availability(page: Page): Promise<{ available: boolean; code: string | null; models: { id: string; isDefault: boolean }[]; scope: { scmScopes: number; repositories: number } }> {
  return page.evaluate(async () => {
    const token = `x.${btoa(JSON.stringify({ global_role: 'Admin', unique_name: 'admin' })).replace(/=+$/, '')}.y`
    return (await fetch('/api/clients/1/chat/availability', { headers: { Authorization: `Bearer ${token}` } })).json()
  })
}

async function screenshots(page: Page, name: string, target: Locator) {
  for (const width of WIDTHS) {
    await page.setViewportSize({ width, height: 1000 })
    await target.scrollIntoViewIfNeeded()
    await page.mouse.move(0, 0)
    await page.screenshot({ path: `${SCREENSHOTS}/${name}-${width}.png`, fullPage: true })
  }

  await page.setViewportSize({ width: 1600, height: 1000 })
}

function modelRow(page: Page, connection: string, name: string) {
  return page.locator(`[data-testid="chat-model-row"][data-connection-name="${connection}"][data-model-name="${name}"]`)
}

// The AI Providers tab replaces the menu of the client with its own menu, so the Chat tab is reached through the link
// back to the configuration. The page keeps the chat settings that it read.
async function openChatTab(page: Page) {
  await page.getByRole('button', { name: 'Back to configuration' }).click()
  await page.getByTestId('client-nav-chat').click()
  await expect(page.getByTestId('chat-scope')).toBeVisible()
}

async function openChatModels(page: Page) {
  await page.goto('/1?tab=ai')
  await page.getByTestId('ai-subnav-chat-models').click()
  await expect(page.getByTestId('chat-models-section')).toBeVisible()
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the chat settings of the mock installation.')
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('a tenant administrator allows chat with a retention of 14 days and allows chat on a tenant connection', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.goto('/tenants/tenant-1?section=compliance')

  const section = page.getByTestId('tenant-chat')
  await expect(page.getByTestId('tenant-chat-installation')).toHaveText('The installation default is currently off: if this tenant follows it, its clients cannot chat.')
  await expect(page.getByTestId('tenant-chat-policy-installationDefault')).toBeChecked()
  await screenshots(page, 'tenant-chat-default', section)

  await page.getByTestId('tenant-chat-policy-allowed').check()
  await page.getByTestId('tenant-chat-retention-tenant').check()
  await page.getByTestId('tenant-chat-retention-days').fill('400')
  await expect(page.getByTestId('tenant-chat-retention-error')).toHaveText('Enter a whole number of days from 1 to 365.')
  await expect(page.getByTestId('tenant-chat-save')).toBeDisabled()
  await page.getByTestId('tenant-chat-retention-days').fill('14')
  await page.getByTestId('tenant-chat-save').click()
  await expect(page.getByTestId('tenant-chat-saved')).toHaveText('Chat settings saved.')

  const connection = page.getByTestId('tenant-chat-connection-row').filter({ hasText: 'Tenant Azure OpenAI' })
  await expect(connection.getByTestId('tenant-chat-connection-toggle')).not.toBeChecked()
  await connection.getByTestId('tenant-chat-connection-toggle').check()
  await expect(page.getByTestId('tenant-chat-connections-saved')).toHaveText('Clients may now use Tenant Azure OpenAI for chat.')
  await screenshots(page, 'tenant-chat-allowed', section)

  // The values stay after a reload, because the mock stores them for the session.
  await page.reload()
  await expect(page.getByTestId('tenant-chat-policy-allowed')).toBeChecked()
  await expect(page.getByTestId('tenant-chat-retention-days')).toHaveValue('14')
  await expect(connection.getByTestId('tenant-chat-connection-toggle')).toBeChecked()

  expect(pageErrors).toEqual([])
})

test('a client administrator selects two chat models and a default and limits the scope to one repository', async ({ page }) => {
  // The test takes both saves, the screenshots of each state and a reload of the app in one run.
  test.slow()
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openChatModels(page)
  await expect(page.getByTestId('chat-models-disabled')).toBeVisible()
  await screenshots(page, 'client-chat-models-forbidden', page.getByTestId('chat-models-section'))

  await mockRequest(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await openChatModels(page)

  // GPT-4o mini of the client connection calls no tools, and chat on the tenant connection is not allowed.
  const mini = modelRow(page, 'Azure OpenAI Prod', 'GPT-4o mini')
  await expect(mini.getByTestId('chat-model-reason')).toHaveText('The model does not support tool calls.')
  await expect(mini.getByTestId('chat-model-select')).toBeDisabled()
  await expect(modelRow(page, 'Tenant Azure OpenAI', 'GPT-4o').getByTestId('chat-model-reason'))
    .toHaveText('The tenant does not allow chat on this connection.')

  await modelRow(page, 'Azure OpenAI Prod', 'GPT-4o').getByTestId('chat-model-select').check()
  await modelRow(page, 'Claude (native)', 'claude-opus-4-5').getByTestId('chat-model-select').check()
  await modelRow(page, 'Claude (native)', 'claude-opus-4-5').getByTestId('chat-model-default').check()
  await expect(modelRow(page, 'Azure OpenAI Prod', 'GPT-4o').getByTestId('chat-model-default')).not.toBeChecked()
  await page.getByTestId('chat-models-save').click()
  await expect(page.getByTestId('chat-models-saved')).toHaveText('Chat models saved.')
  await screenshots(page, 'client-chat-models', page.getByTestId('chat-models-section'))

  await openChatTab(page)
  await page.getByTestId('chat-scm-mode-selected').check()
  const acme = page.locator('[data-testid="chat-scope-entry"][data-scope-name="Acme"]')
  await acme.getByTestId('chat-scope-select').check()
  await expect(acme.getByTestId('chat-scope-repositories')).toBeVisible()
  await acme.locator('[data-testid="chat-repository-select"][data-repository="acme/shop"]').check()
  await page.getByTestId('chat-source-mode-none').check()
  await page.getByTestId('chat-scope-save').click()
  await expect(page.getByTestId('chat-scope-saved')).toHaveText('Chat scope saved.')
  await screenshots(page, 'client-chat-scope', page.getByTestId('chat-scope'))

  // The scope save kept the models of the first save, and the availability confirms both.
  const answer = await availability(page)
  expect(answer).toMatchObject({ available: true, code: null, scope: { scmScopes: 1, repositories: 1 } })
  expect(answer.models.map((model) => [model.id, model.isDefault])).toEqual([['m-opus', true], ['m-gpt4o', false]])

  await page.reload()
  await expect(acme.locator('[data-testid="chat-repository-select"][data-repository="acme/shop"]')).toBeChecked()
  await expect(acme.locator('[data-testid="chat-repository-select"][data-repository="acme/billing"]')).not.toBeChecked()
  await openChatModels(page)
  await expect(modelRow(page, 'Claude (native)', 'claude-opus-4-5').getByTestId('chat-model-default')).toBeChecked()
  await expect(modelRow(page, 'Azure OpenAI Prod', 'GPT-4o').getByTestId('chat-model-select')).toBeChecked()

  expect(pageErrors).toEqual([])
})

test('a save after the tenant forbids chat shows the message of the API and keeps the change', async ({ page }) => {
  await login(page)
  await mockRequest(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await page.goto('/1?tab=chat')
  await page.getByTestId('chat-scm-mode-selected').check()
  const acme = page.locator('[data-testid="chat-scope-entry"][data-scope-name="Acme"]')
  await acme.getByTestId('chat-scope-select').check()
  // A tenant administrator forbids chat while the client administrator edits the scope. ProPR reads the policy again
  // when it stores the change and refuses it.
  await mockRequest(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'forbidden' })
  await page.getByTestId('chat-scope-save').click()

  await expect(page.getByTestId('chat-scope-error'))
    .toHaveText('The tenant of this client does not allow chat. A tenant administrator allows it in the settings of the tenant.')
  await expect(acme.getByTestId('chat-scope-select')).toBeChecked()
  await screenshots(page, 'client-chat-scope-refused', page.getByTestId('chat-scope'))
})

test('when the license stops covering the chat during an edit, ProPR refuses each save and the pages disable the changed forms', async ({ page }) => {
  await login(page)
  await mockRequest(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })

  // The tenant administrator changes the retention, and the license changes before the save.
  await page.goto('/tenants/tenant-1?section=compliance')
  await page.getByTestId('tenant-chat-retention-tenant').check()
  await page.getByTestId('tenant-chat-retention-days').fill('14')
  await expect(page.getByTestId('tenant-chat-save')).toBeEnabled()
  await mockRequest(page, '/api/__mock/chat/license?enabled=false')
  await page.getByTestId('tenant-chat-save').click()
  const tenantSection = page.getByTestId('tenant-chat')
  await expect(tenantSection.getByTestId('chat-unlicensed')).toHaveText(NOT_IN_LICENSE)
  await expect(page.getByTestId('tenant-chat-retention-days')).toHaveValue('14')
  await expect(page.getByTestId('tenant-chat-save')).toBeDisabled()
  await expect(page.getByTestId('tenant-chat-policy-forbidden')).toBeDisabled()
  const connectionToggle = page.getByTestId('tenant-chat-connection-toggle').first()
  await connectionToggle.check()
  await expect(page.getByTestId('tenant-chat-connections').getByTestId('chat-unlicensed')).toHaveText(NOT_IN_LICENSE)
  await expect(connectionToggle).not.toBeChecked()
  await expect(connectionToggle).toBeDisabled()
  await screenshots(page, 'tenant-chat-unlicensed', tenantSection)

  // The client administrator changes the scope and the models, and the license changes before the save of the models.
  await mockRequest(page, '/api/__mock/chat/license?enabled=true')
  await page.goto('/1?tab=chat')
  await page.getByTestId('chat-scm-mode-selected').check()
  await page.getByRole('button', { name: 'AI Providers' }).click()
  await page.getByTestId('ai-subnav-chat-models').click()
  const gpt = modelRow(page, 'Azure OpenAI Prod', 'GPT-4o').getByTestId('chat-model-select')
  await gpt.check()
  await expect(page.getByTestId('chat-models-save')).toBeEnabled()
  await mockRequest(page, '/api/__mock/chat/license?enabled=false')
  await page.getByTestId('chat-models-save').click()
  await expect(page.getByTestId('chat-models-section').getByTestId('chat-unlicensed')).toHaveText(NOT_IN_LICENSE)
  await expect(gpt).toBeChecked()
  await expect(gpt).toBeDisabled()
  await expect(page.getByTestId('chat-models-save')).toBeDisabled()
  await screenshots(page, 'client-chat-models-unlicensed', page.getByTestId('chat-models-section'))

  await openChatTab(page)
  await expect(page.getByTestId('chat-scope').getByTestId('chat-unlicensed')).toHaveText(NOT_IN_LICENSE)
  await expect(page.getByTestId('chat-scm-mode-selected')).toBeChecked()
  await expect(page.getByTestId('chat-scm-mode-all')).toBeDisabled()
  await expect(page.getByTestId('chat-scope-save')).toBeDisabled()
  await screenshots(page, 'client-chat-scope-unlicensed', page.getByTestId('chat-scope'))
})

test('without the chat in the license at the start of the app, the pages leave out the chat settings', async ({ page }) => {
  await login(page)
  await mockRequest(page, '/api/__mock/chat/license?enabled=false')
  expect((await availability(page)).code).toBe('chat_unlicensed')

  // The session reads the capabilities at the start of the app, so the pages open after the switch.
  await page.goto('/tenants/tenant-1?section=compliance')
  await expect(page.locator('.sidebar-nav-link').filter({ hasText: 'Compliance' })).toBeVisible()
  await expect(page.locator('.sidebar-nav-link').filter({ hasText: 'Chat agents' })).toHaveCount(0)
  await expect(page.getByTestId('tenant-chat-policy-allowed')).toHaveCount(0)
  await expect(page.getByTestId('tenant-chat-connection-toggle')).toHaveCount(0)

  await page.goto('/1')
  await page.locator('.sidebar-nav-link').filter({ hasText: 'AI Providers' }).click()
  await expect(page.getByTestId('ai-subnav-passes')).toBeVisible()
  await expect(page.getByTestId('ai-subnav-chat-models')).toHaveCount(0)
  await expect(page.getByTestId('client-nav-chat')).toHaveCount(0)
  await expect(page.getByTestId('client-nav-chat-agents')).toHaveCount(0)
})

test('repositories that left the pull request list leave the selection, and both sections say so before the save', async ({ page }) => {
  await login(page)
  await mockRequest(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await page.goto('/1?tab=chat')
  await page.getByTestId('chat-scm-mode-selected').check()
  const acme = page.locator('[data-testid="chat-scope-entry"][data-scope-name="Acme"]')
  await acme.getByTestId('chat-scope-select').check()
  await acme.locator('[data-testid="chat-repository-select"][data-repository="acme/shop"]').check()
  await acme.locator('[data-testid="chat-repository-select"][data-repository="acme/billing"]').check()
  await page.getByTestId('chat-scope-save').click()
  await expect(page.getByTestId('chat-scope-saved')).toHaveText('Chat scope saved.')

  // One of the two repositories leaves the index: the tab names it, and the save is open without another edit.
  await mockRequest(page, '/api/__mock/chat/index-removal?scopeId=provider-scope-github-1&repositoryId=101')
  await page.goto('/1?tab=chat')
  await expect(page.getByTestId('chat-scope-removal')).toHaveText(["The repository acme/shop in the scope 'Acme': the pull request list no longer covers it."])
  await expect(page.getByTestId('chat-scope-save')).toBeEnabled()
  await screenshots(page, 'client-chat-scope-removed-repository', page.getByTestId('chat-scope'))

  // The other one leaves as well: the scope leaves the selection, because an empty list would cover every repository.
  await mockRequest(page, '/api/__mock/chat/index-removal?scopeId=provider-scope-github-1&repositoryId=102')
  await page.goto('/1?tab=chat')
  await expect(page.getByTestId('chat-scope-removal')).toHaveText([
    "The scope 'Acme': the pull request list covers none of the repositories that limited it. Select it again to give the chat every repository of the scope or to choose other repositories.",
  ])
  await expect(acme.getByTestId('chat-scope-select')).not.toBeChecked()
  await expect(page.getByTestId('chat-scope-save')).toBeEnabled()
  await screenshots(page, 'client-chat-scope-lost-repositories', page.getByTestId('chat-scope'))

  await page.getByRole('button', { name: 'AI Providers' }).click()
  await page.getByTestId('ai-subnav-chat-models').click()
  await expect(page.getByTestId('chat-models-scope-note')).toHaveText(
    'A save of the chat models also removes entries from the stored chat scope that ProPR no longer accepts. The Chat tab of the client names them.',
  )
  await modelRow(page, 'Azure OpenAI Prod', 'GPT-4o').getByTestId('chat-model-select').check()
  await screenshots(page, 'client-chat-models-scope-note', page.getByTestId('chat-models-section'))
  await page.getByTestId('chat-models-save').click()
  await expect(page.getByTestId('chat-models-saved')).toHaveText('Chat models saved.')

  // The save of the models stored the scope without Acme, and no scope covers every repository of Acme.
  const stored = await page.evaluate(async () => (await (await fetch('/api/clients/1/chat/settings')).json()).scope)
  expect(stored).toEqual({ scmScopeMode: 'selected', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] })
  await expect(page.getByTestId('chat-models-scope-note')).toHaveCount(0)
})
