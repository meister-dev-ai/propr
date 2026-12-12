// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

async function request<T>(page: Page, path: string, method: string, body?: unknown): Promise<T> {
  const answer = await page.evaluate(async ([target, verb, payload]) => {
    const response = await fetch(target, { method: verb, headers: { 'Content-Type': 'application/json' }, body: payload })
    return { ok: response.ok, text: await response.text() }
  }, [path, method, body === undefined ? undefined : JSON.stringify(body)] as const)
  expect(answer.ok, answer.text).toBe(true)
  return (answer.text ? JSON.parse(answer.text) : undefined) as T
}

interface Saved { definition: { id: string } }

// Signs in as the administrator, allows chat with two models in the client 1 and gives the client a skill and an agent.
async function prepare(page: Page): Promise<{ agentId: string }> {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await request(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await request(page, '/api/clients/1/chat/settings', 'PUT', {
    models: [{ configuredModelId: 'm-gpt4o', isDefault: true, reasoningLevel: null }, { configuredModelId: 'm-opus', isDefault: false, reasoningLevel: null }],
    scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'none', proCursorSourceIds: [] },
  })
  const skill = await request<Saved>(page, '/api/clients/1/ai-definitions', 'POST', {
    kind: 'skill',
    enabled: true,
    content: {
      name: 'Release notes', description: 'Writes release notes for merged pull requests.', text: 'Write one line for each pull request. Follow template.md.',
      repositories: [], agent: null, files: [{ path: 'template.md', text: '- Title (number)' }],
    },
  })
  const agent = await request<Saved>(page, '/api/clients/1/ai-definitions', 'POST', {
    kind: 'agent',
    enabled: true,
    content: {
      name: 'Release manager', description: 'Plans and describes releases.', text: 'You help with releases.', repositories: [], files: [],
      agent: { toolGroups: ['pullRequests'], skillMode: 'selected', skillIds: [skill.definition.id], configuredModelId: 'm-opus', reasoningLevel: null },
    },
  })
  return { agentId: agent.definition.id }
}

async function openGeneralChat(page: Page) {
  await page.goto('/pull-requests')
  await page.getByTestId('chat-toggle').click()
  await page.getByTestId('chat-client').selectOption('1')
  await expect(page.getByTestId('chat-empty')).toBeVisible()
}

const shot = (page: Page, name: string) => page.screenshot({ path: `${SCREENSHOTS}/chat-agents-${name}.png` })
const entry = (page: Page, name: string) => page.locator(`[data-testid="chat-setup-entry"][data-name="${name}"]`)

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the chat of the mock installation.')
  test.slow()
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('a user selects an agent and a skill, and the conversation continues with the agent', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await prepare(page)
  await openGeneralChat(page)

  await page.getByTestId('chat-skills-toggle').click()
  await expect(page.getByTestId('chat-skill-option')).toHaveCount(4)
  await shot(page, 'skills')
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('chat-skills')).toHaveCount(0)
  await expect(page.getByTestId('chat-panel')).toBeVisible()

  // The agent proposes its model and offers only its own skill.
  await page.getByTestId('chat-agent').selectOption({ label: 'Release manager' })
  await expect(page.getByTestId('chat-model')).toHaveValue('m-opus')
  await page.getByTestId('chat-skills-toggle').click()
  await expect(page.getByTestId('chat-skill-option')).toHaveCount(1)
  await page.locator('[data-testid="chat-skill-option"][data-name="Release notes"]').click()
  await expect(page.getByTestId('chat-skill')).toHaveText('Release notes')
  await expect(page.getByTestId('chat-input')).toBeFocused()
  await shot(page, 'selected')

  await page.getByTestId('chat-input').fill('Describe the release.')
  await page.getByTestId('chat-send').click()
  await expect(page.getByTestId('chat-turn-setup')).toHaveText('Agent Release manager · Skill Release notes')
  await expect(page.getByTestId('chat-skill')).toHaveCount(0)
  await expect(page.getByTestId('chat-usage')).toBeVisible()
  await shot(page, 'answer')

  // The stored message keeps both names, and the next message has the agent and no skill.
  await page.reload()
  await expect(page.getByTestId('chat-turn-setup')).toHaveText('Agent Release manager · Skill Release notes')
  await expect(page.getByTestId('chat-agent').locator('option:checked')).toHaveText('Release manager')
  await page.getByTestId('chat-input').fill('And the next one?')
  await page.getByTestId('chat-send').click()
  await expect(page.getByTestId('chat-turn-setup').nth(1)).toHaveText('Agent Release manager')
  expect(errors).toEqual([])
})

test('a user reads the instruction of the tenant and the files of a skill', async ({ page }) => {
  await prepare(page)
  await openGeneralChat(page)
  await page.getByTestId('chat-setup').click()
  await expect(page.getByTestId('chat-setup-agent')).toContainText('The agent General answers.')
  await entry(page, 'Tone').getByTestId('chat-setup-read').click()
  await expect(entry(page, 'Tone').getByTestId('chat-setup-text')).toContainText('Answer in short sentences.')
  await entry(page, 'Release notes').getByTestId('chat-setup-read').click()
  await expect(entry(page, 'Release notes').getByTestId('chat-setup-file')).toHaveText('- Title (number)')
  await shot(page, 'setup')
  await page.setViewportSize({ width: 760, height: 1000 })
  await shot(page, 'setup-760')
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('chat-setup-dialog')).toHaveCount(0)
  await expect(page.getByTestId('chat-panel')).toBeVisible()
})

test('the panel offers the current agents after an administrator deleted the selected one', async ({ page }) => {
  const { agentId } = await prepare(page)
  await openGeneralChat(page)
  await page.getByTestId('chat-agent').selectOption({ label: 'Release manager' })
  await request(page, `/api/clients/1/ai-definitions/${agentId}`, 'DELETE')
  await page.getByTestId('chat-input').fill('Describe the release.')
  await page.getByTestId('chat-send').click()
  await expect(page.getByTestId('chat-send-error')).toContainText('The selected agent is not available in this client any more.')
  await expect(page.getByTestId('chat-agent')).toHaveCount(0)
  await expect(page.getByTestId('chat-input')).toHaveValue('Describe the release.')
  await shot(page, 'refused')
})

test('the panel states that the selected agent is gone before the user sends the message', async ({ page }) => {
  const { agentId } = await prepare(page)
  await openGeneralChat(page)
  await page.getByTestId('chat-agent').selectOption({ label: 'Release manager' })
  await request(page, `/api/clients/1/ai-definitions/${agentId}`, 'DELETE')
  await page.getByTestId('chat-skills-toggle').click()
  await expect(page.getByTestId('chat-selection-note')).toHaveText('The agent "Release manager" is not available any more. The next message goes to the agent General.')
  await shot(page, 'selection-gone')
})

test('without agents in the license, the panel offers the skills only', async ({ page }) => {
  await prepare(page)
  await request(page, '/api/__mock/ai-definitions/agents-license?enabled=false', 'POST')
  await openGeneralChat(page)
  await expect(page.getByTestId('chat-skills-toggle')).toBeVisible()
  await expect(page.getByTestId('chat-agent')).toHaveCount(0)
})
