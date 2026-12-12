// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'
const PR_42 = '/pull-requests/view?' + new URLSearchParams({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: '1' })

async function request(page: Page, path: string, method: string, body: unknown) {
  const status = await page.evaluate(async ([target, verb, payload]) => (await fetch(target, {
    method: verb, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload),
  })).status, [path, method, body] as const)
  expect(status).toBe(200)
}

// Signs in as the administrator of the mock installation and allows chat with two models in the client 1.
async function signIn(page: Page, allowed = true) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  if (allowed) await allowChat(page)
}

async function allowChat(page: Page) {
  await request(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await request(page, '/api/clients/1/chat/settings', 'PUT', {
    models: [{ configuredModelId: 'm-gpt4o', isDefault: true, reasoningLevel: null }, { configuredModelId: 'm-opus', isDefault: false, reasoningLevel: null }],
    scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'none', proCursorSourceIds: [] },
  })
}

async function ask(page: Page, text: string) {
  await page.getByTestId('chat-input').fill(text)
  await page.getByTestId('chat-input').press('Control+Enter')
}

async function openGeneralChat(page: Page) {
  await page.goto('/pull-requests')
  await page.getByTestId('chat-toggle').click()
  await page.getByTestId('chat-client').selectOption('1')
  await expect(page.getByTestId('chat-empty')).toBeVisible()
}

const shot = (page: Page, name: string) => page.screenshot({ path: `${SCREENSHOTS}/chat-${name}.png` })

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the chat of the mock installation.')
  // The scripted answers run in real time, and each test loads the app several times from the development server.
  test.slow()
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('a user asks in a general chat and sees the tool steps, the streamed answer and the usage', async ({ page }) => {
  const errors: string[] = []
  const images: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  page.on('request', sent => { if (new URL(sent.url()).hostname === 'images.example.com') images.push(sent.url()) })
  await signIn(page)
  await openGeneralChat(page)
  await expect(page.getByTestId('chat-context')).toHaveText(/^Pull requests and repositories of /)
  await expect(page.getByTestId('chat-retention')).toHaveText('ProPR deletes this conversation 30 days after its last message.')
  await shot(page, 'general-empty')

  await ask(page, 'Which pull request is open?')
  await expect(page.getByTestId('chat-question')).toHaveText('Which pull request is open?')
  await expect(page.getByTestId('chat-stop')).toBeVisible()
  await expect(page.getByTestId('chat-steps')).toContainText('Reading pull request #42 in acme/shop')
  await expect(page.getByTestId('chat-answer')).toContainText('Pull request #42')
  await shot(page, 'general-running')

  await expect(page.getByTestId('chat-send')).toBeVisible()
  await expect(page.getByTestId('chat-input')).toHaveValue('')
  await expect(page.getByTestId('chat-steps').locator('summary')).toHaveText('2 steps')
  await page.getByTestId('chat-steps').locator('summary').click()
  await expect(page.getByTestId('chat-step')).toHaveText(['4 of 4 pull requests in acme/shop', 'Pull request #42 in acme/shop'])
  await expect(page.getByTestId('chat-usage')).toHaveText('Last answer: 2,480 input tokens, 164 output tokens, $0.01.')

  // The image of the answer is a link, so the browser sends no request to its address.
  const answer = page.getByTestId('chat-answer')
  await expect(answer.locator('img')).toHaveCount(0)
  await expect(answer.getByRole('link', { name: 'Diagram of the checkout' })).toHaveAttribute('href', 'https://images.example.com/checkout.png')
  expect(images).toEqual([])
  await shot(page, 'general-answer')
  expect(errors).toEqual([])
})

test('a PR chat belongs to the pull request and stays open on the pull request list', async ({ page }) => {
  await signIn(page)
  await page.goto(PR_42)
  await page.getByTestId('chat-toggle').click()
  await expect(page.getByTestId('chat-context')).toHaveText('Pull request #42 in acme/shop')
  await ask(page, 'What does this change?')
  await expect(page.getByTestId('chat-answer')).toContainText('The build succeeded.')
  await shot(page, 'pull-request')

  await page.getByTestId('chat-subject-general').click()
  await expect(page.getByTestId('chat-empty')).toBeVisible()
  await page.getByTestId('chat-subject-pullRequest').click()
  await expect(page.getByTestId('chat-question')).toHaveText('What does this change?')

  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  await expect(page.getByTestId('chat-question')).toHaveText('What does this change?')
  await expect(page.getByTestId('chat-context')).toHaveText('Pull request #42 in acme/shop')
  await shot(page, 'pull-request-on-list')
})

test('a user renames a conversation and deletes it after the confirmation', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'Which pull request is open?')
  await expect(page.getByTestId('chat-usage')).toBeVisible()

  await page.getByTestId('chat-menu-toggle').click()
  await expect(page.getByTestId('chat-menu-entry')).toHaveCount(1)
  await page.getByTestId('chat-menu-rename').click()
  await page.getByTestId('chat-rename-input').fill('Open pull requests')
  await page.getByTestId('chat-rename-save').click()
  await expect(page.getByTestId('chat-menu-open')).toContainText('Open pull requests')
  await shot(page, 'menu')

  await page.getByTestId('chat-menu-delete').click()
  await expect(page.getByRole('alertdialog')).toContainText('Delete this conversation? ProPR deletes it at once.')
  await page.getByRole('alertdialog').getByRole('button', { name: 'Delete' }).click()
  await expect(page.getByTestId('chat-menu-empty')).toBeVisible()
  await expect(page.getByTestId('chat-empty')).toBeVisible()
})

test('a user stops a running answer', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'A slow answer, please.')
  await expect(page.getByTestId('chat-answer')).toContainText('Sentence 1')
  await page.getByTestId('chat-stop').click()
  await expect(page.getByTestId('chat-stopped')).toHaveText('Stopped')
  await expect(page.getByTestId('chat-answer')).not.toContainText('Sentence 40')
  await expect(page.getByTestId('chat-send')).toBeVisible()
})

test('the panel shows the waiting, a failure and the reason why the chat is off', async ({ page }) => {
  await signIn(page, false)
  await page.goto('/pull-requests')
  await page.getByTestId('chat-toggle').click()
  await page.getByTestId('chat-client').selectOption('1')
  await expect(page.getByTestId('chat-unavailable')).toHaveText('The tenant of this client does not allow chat. A tenant administrator allows it in the settings of the tenant.')
  await shot(page, 'unavailable')

  // The panel stays open after a reload and reads the availability again.
  await allowChat(page)
  await page.reload()
  await expect(page.getByTestId('chat-empty')).toBeVisible()
  await ask(page, 'A queued message.')
  await expect(page.getByTestId('chat-progress')).toHaveText('Waiting for a free slot.')
  await page.getByTestId('chat-stop').click()
  await expect(page.getByTestId('chat-stopped')).toBeVisible()
  await ask(page, 'This one must fail.')
  await expect(page.getByTestId('chat-failed')).toHaveText('The provider of the model did not answer. Send the message again later.')
  await shot(page, 'failed')
})

test('in a narrow window the panel lies over the content and Escape closes it', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  // Beside the panel, the list ends where the panel begins.
  const panel = await page.getByTestId('chat-panel').boundingBox()
  const list = await page.getByTestId('pull-requests-table').boundingBox()
  expect(panel!.width).toBe(420)
  expect(list!.x + list!.width).toBeLessThanOrEqual(panel!.x)
  await page.setViewportSize({ width: 900, height: 900 })
  await expect.poll(async () => {
    const covered = await page.getByTestId('pull-requests-table').boundingBox()
    return covered!.x + covered!.width
  }).toBeGreaterThan(480)
  await shot(page, 'narrow')
  await page.getByTestId('chat-input').press('Escape')
  await expect(page.getByTestId('chat-panel')).toHaveCount(0)
  await expect(page.getByTestId('chat-toggle')).toBeFocused()
})

test('a reload during a running answer shows the steps, the text so far and then the whole answer', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'A slow answer, please.')
  await expect(page.getByTestId('chat-answer')).toContainText('Sentence 2')
  await page.reload()
  await expect(page.getByTestId('chat-question')).toHaveText('A slow answer, please.')
  await expect(page.getByTestId('chat-answer')).toContainText('Sentence 1 of the long answer. Sentence 2')
  await expect(page.getByTestId('chat-stop')).toBeVisible()

  await page.getByTestId('chat-menu-toggle').click()
  await expect(page.getByTestId('chat-menu-running')).toContainText('Answer in progress')
  await shot(page, 'menu-running')
  await page.getByTestId('chat-menu-toggle').click()

  await expect(page.getByTestId('chat-send')).toBeVisible({ timeout: 25_000 })
  await expect(page.getByTestId('chat-answer')).toContainText('Sentence 40 of the long answer.')
})

test('a second tab shows the same turn, and its Stop ends the turn in both tabs', async ({ page, context }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'A slow answer, please.')
  await expect(page.getByTestId('chat-answer')).toContainText('Sentence 1')

  // The tab that a page opens starts with a copy of its session storage, which holds the settings of the mock chat.
  const opened = context.waitForEvent('page')
  await page.evaluate(() => { window.open('/pull-requests') })
  const second = await opened
  await expect(second.getByTestId('chat-answer')).toContainText('Sentence 1')
  await second.getByTestId('chat-stop').click()
  await expect(second.getByTestId('chat-stopped')).toBeVisible()
  await expect(page.getByTestId('chat-stopped')).toBeVisible()
  await expect(page.getByTestId('chat-send')).toBeVisible()
})

test('an answer that ends while the panel is closed leaves a mark and a notice that opens it', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'Which pull request is open?')
  await expect(page.getByTestId('chat-stop')).toBeVisible()
  await page.getByTestId('chat-close').click()
  await page.getByRole('link', { name: 'Clients' }).first().click()
  await page.waitForURL('**/clients')

  await expect(page.getByTestId('chat-finished')).toContainText('ProPR finished the answer in "Which pull request is open?".')
  await shot(page, 'finished')
  await page.goBack()
  await expect(page.getByTestId('chat-finished-mark')).toBeVisible()
  await shot(page, 'finished-mark')
  await page.goForward()
  await page.getByTestId('chat-finished-open').click()
  await page.waitForURL('**/pull-requests')
  await expect(page.getByTestId('chat-answer')).toContainText('The build succeeded.')
  await expect(page.getByTestId('chat-finished')).toHaveCount(0)
  await expect(page.getByTestId('chat-finished-mark')).toHaveCount(0)
})

test('the panel continues after a broken stream and after the loss of the instance', async ({ page }) => {
  await signIn(page)
  await openGeneralChat(page)
  await ask(page, 'A broken stream.')
  await expect(page.getByTestId('chat-answer')).toContainText('Pull request #42')
  await expect(page.getByTestId('chat-send')).toBeVisible()
  await expect(page.getByTestId('chat-answer')).toContainText('The build succeeded.')

  await ask(page, 'Please resume.')
  const turn = page.getByTestId('chat-turn').last()
  await expect(turn.getByTestId('chat-answer')).toHaveText('This half of the sentence is')
  await expect(page.getByTestId('chat-notice')).toHaveText('ProPR continued this answer after an interruption.')
  await expect(turn.getByTestId('chat-answer')).not.toContainText('This half')
  await shot(page, 'resumed')
  await expect(turn.getByTestId('chat-answer')).toContainText('The build succeeded.')
})
