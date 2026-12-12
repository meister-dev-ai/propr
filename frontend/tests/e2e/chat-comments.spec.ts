// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'
const VIEW = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187', clientId: '1' }

async function request(page: Page, path: string, method: string, body?: unknown) {
  const status = await page.evaluate(async ([target, verb, payload]) => (await fetch(target, {
    method: verb, headers: { 'Content-Type': 'application/json' }, body: payload === undefined ? undefined : JSON.stringify(payload),
  })).status, [path, method, body] as const)
  expect(status).toBe(200)
}

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await request(page, '/api/__mock/pull-requests/view/comment-user?name=alice', 'POST')
  await request(page, '/api/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })
  await request(page, '/api/clients/1/chat/settings', 'PUT', {
    models: [{ configuredModelId: 'm-gpt4o', isDefault: true, reasoningLevel: null }],
    scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'none', proCursorSourceIds: [] },
  })
}

// Opens the pull request and lets the chat prepare a comment on a line, a general comment and a reply.
async function prepareComments(page: Page, tab: 'conversation' | 'changes') {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...VIEW, tab }))
  // The development server compiles the view at the first visit.
  await expect(page.getByTestId(`pr-panel-${tab}`).getByTestId(tab === 'changes' ? 'browser-diff-section' : 'retained-thread').first()).toBeVisible({ timeout: 30_000 })
  await page.getByTestId('chat-toggle').click()
  await page.getByTestId('chat-input').fill('Draft comments on the open points.')
  await page.getByTestId('chat-input').press('Control+Enter')
  await expect(page.getByTestId('chat-comment')).toHaveCount(3, { timeout: 20_000 })
  return page.getByTestId('chat-comment')
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the chat of the mock installation.')
  test.slow()
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('the user adds, posts and discards the comments that the chat prepared', async ({ page }) => {
  const errors: string[] = []
  page.on('pageerror', (error) => errors.push(error.message))
  await login(page)
  const cards = await prepareComments(page, 'changes')
  const [line, general, reply] = [cards.nth(0), cards.nth(1), cards.nth(2)]
  await expect(page.getByTestId('chat-comment-place')).toHaveText(['src/cart.ts, line 39', 'General comment', 'Reply to a thread'])
  await expect(page.getByTestId('chat-comment-state')).toHaveText(['Not posted', 'Not posted', 'Not posted'])
  await expect(reply.getByTestId('chat-comment-thread')).toContainText('Thread: ')
  await expect(line.locator('pre')).toContainText('applyDiscount(cart, subtotal)')
  await line.scrollIntoViewIfNeeded()
  await page.screenshot({ path: `${SCREENSHOTS}/chat-comments.png` })

  // A comment that the user edited appears as a draft in the open PR view.
  await line.getByTestId('chat-comment-edit').click()
  await line.getByTestId('chat-comment-text').fill('Compute the subtotal once.')
  await line.screenshot({ path: `${SCREENSHOTS}/chat-comment-edit.png` })
  await line.getByTestId('chat-comment-review').click()
  await expect(line.getByTestId('chat-comment-state')).toHaveText('In your review')
  await expect(page.getByTestId('review-bar-count')).toHaveText('Your review has 1 draft.')
  const draft = page.getByTestId('pr-panel-changes').getByTestId('review-draft')
  await expect(draft).toContainText('Compute the subtotal once.')
  await page.screenshot({ path: `${SCREENSHOTS}/chat-comment-in-review.png` })

  await reply.getByTestId('chat-comment-post').click()
  await expect(reply.getByTestId('chat-comment-state')).toHaveText('Posted')
  await general.getByTestId('chat-comment-discard').click()
  await expect(general.getByTestId('chat-comment-state')).toHaveText('Discarded')

  // The draft that the user posts in the PR view counts as posted in the chat.
  await page.getByTestId('review-open-submit').click()
  await page.getByTestId('review-submit-dialog').getByTestId('review-submit').click()
  await expect(line.getByTestId('chat-comment-state')).toHaveText('Posted')
  await page.getByTestId('pr-tab-conversation').click()
  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.locator('[data-thread-id="file:src/cart.ts:40:9003"] .retained-comment').last()).toContainText('The last code wins.')
  await expect(conversation.getByTestId('retained-thread').filter({ hasText: 'Compute the subtotal once.' })).toHaveCount(1)
  await page.screenshot({ path: `${SCREENSHOTS}/chat-comments-decided.png` })

  // The decisions stay with the conversation.
  await page.reload()
  await expect(page.getByTestId('chat-comment-state')).toHaveText(['Posted', 'Discarded', 'Posted'], { timeout: 30_000 })
  expect(errors).toEqual([])
})

test('a comment on lines that a push changed can become a general comment, and a refused comment stays in the review', async ({ page }) => {
  await login(page)
  const cards = await prepareComments(page, 'conversation')
  const line = cards.nth(0)
  await request(page, `/api/__mock/pull-requests/view/push?${new URLSearchParams(VIEW)}`, 'POST')
  await line.getByTestId('chat-comment-post').click()
  await expect(line.getByTestId('chat-comment-message')).toContainText('The pull request has a new revision.')
  await expect(line.getByTestId('chat-comment-state')).toHaveText('Not posted')
  await line.screenshot({ path: `${SCREENSHOTS}/chat-comment-changed-lines.png` })
  await line.getByTestId('chat-comment-general').click()
  await expect(line.getByTestId('chat-comment-place')).toHaveText('General comment')
  await line.getByTestId('chat-comment-post').click()
  await expect(line.getByTestId('chat-comment-state')).toHaveText('Posted')
  const posted = page.getByTestId('pr-panel-conversation').getByTestId('retained-thread').filter({ hasText: 'and pass it to applyDiscount' })
  await expect(posted).toHaveCount(1)
  await expect(posted).not.toContainText('src/cart.ts')

  await request(page, '/api/__mock/pull-requests/view/comment-outcome?code=write_unconfirmed', 'POST')
  const general = cards.nth(1)
  await general.getByTestId('chat-comment-post').click()
  await expect(general.getByTestId('chat-comment-state')).toHaveText('In your review')
  await expect(general.getByTestId('chat-comment-message')).toBeVisible()
  await expect(page.getByTestId('review-bar-count')).toHaveText('Your review has 1 draft.')
  await general.screenshot({ path: `${SCREENSHOTS}/chat-comment-refused.png` })
})

test('the comments fit the narrow window', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 })
  await login(page)
  const cards = await prepareComments(page, 'conversation')
  await cards.nth(0).scrollIntoViewIfNeeded()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true)
  expect(await page.getByTestId('chat-messages').evaluate((list) => list.scrollWidth <= list.clientWidth)).toBe(true)
  await page.screenshot({ path: `${SCREENSHOTS}/chat-comments-narrow.png` })
})
