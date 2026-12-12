// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

// On acme/shop #42 the comments 9002, 9004 and 9011 are alice's, and the other comments are Bob's or ProPR's.
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }
const NOT_OWN = 'You can edit and delete only comments of the account alice of your token Forgejo work.'

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

// The mock login signs in as the administrator, so the comment mocks act for the persona that this request chooses.
async function actAs(page: Page, name: 'alice' | 'victor') {
  const status = await page.evaluate(async (persona) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-user?name=${persona}`, { method: 'POST' })).status, name)
  expect(status).toBe(200)
}

async function forceNextWrite(page: Page, code: string) {
  const status = await page.evaluate(async (outcome) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-outcome?code=${outcome}`, { method: 'POST' })).status, code)
  expect(status).toBe(200)
}

// The controls on the comments follow the comment access of the user.
// The page applies the answer after the response, so the helper waits for two frames after it.
async function commentAccess(page: Page) {
  await page.waitForResponse((response) => response.url().includes('/pull-requests/view/comment-access') && response.ok())
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
}

async function openConversation(page: Page) {
  const access = commentAccess(page)
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...FORGEJO, clientId: '1' }))
  await access
  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.getByTestId('retained-thread').first()).toBeVisible()
  return conversation
}

async function openChanges(page: Page) {
  const access = commentAccess(page)
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...FORGEJO, clientId: '1', tab: 'changes' }))
  await access
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('browser-diff-section').first()).toBeVisible()
  await changes.getByTestId('diff-mode-line-by-line').click()
  return changes
}

const thread = (scope: Locator, threadId: string) => scope.locator(`[data-thread-id="${threadId}"]`)

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('edits and deletes a comment of the user in the Conversation tab', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page)

  const general = thread(conversation, 'comment-9001')
  const [question, answer] = [general.locator('.retained-comment').nth(0), general.locator('.retained-comment').nth(1)]
  await expect(question.getByTestId('own-comment-actions')).toHaveCount(0)
  await expect(answer.getByTestId('retained-comment-own')).toHaveText('You')
  await expect(thread(conversation, 'comment-9007').getByTestId('own-comment-actions')).toHaveCount(0)
  await expect(thread(conversation, 'review-9008').getByTestId('own-comment-actions')).toHaveCount(0)

  // The edit composer takes the place of the text and starts with the posted text, including its quote.
  await answer.getByTestId('own-comment-edit').click()
  const editor = answer.getByTestId('comment-composer')
  await expect(editor).toHaveAttribute('aria-label', 'Edit your comment')
  const text = editor.getByTestId('comment-composer-text')
  await expect(text).toHaveValue('> Does this also apply to items that are already reduced?\n\nYes, for now. I will ask product before we release it.')
  await expect(text).toBeFocused()
  await expect(answer.locator('.retained-comment-body')).toHaveCount(0)
  await text.fill('> Does this also apply to items that are already reduced?\n\nYes. Product confirmed it for the **first release**.')
  await editor.getByTestId('comment-composer-preview-mode').click()
  await expect(editor.getByTestId('comment-composer-preview').locator('strong')).toHaveText('first release')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-own-comment-edit.png` })
  await editor.getByTestId('comment-composer-write').click()
  await text.press('Control+Enter')

  await expect(editor).toHaveCount(0)
  await expect(answer.locator('.retained-comment-body')).toContainText('Product confirmed it for the first release.')
  await expect(answer.locator('.retained-comment-edited')).toHaveText('edited')

  // Cancel keeps the comment, and Delete removes it after the question.
  await answer.getByTestId('own-comment-delete').click()
  const dialog = page.locator('.confirm-dialog')
  await expect(dialog).toContainText('Delete your comment on Forgejo? The comment cannot be restored.')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-own-comment-delete.png` })
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(general.locator('.retained-comment')).toHaveCount(2)

  await answer.getByTestId('own-comment-delete').click()
  await dialog.getByRole('button', { name: 'Delete' }).click()
  await expect(general.locator('.retained-comment')).toHaveCount(1)
  await expect(general).not.toContainText('Product confirmed it')
  await expect(general).toContainText('Does this also apply to items that are already reduced? The ticket does not say.')

  // The deletion stays after the conversation is read again.
  await page.reload()
  await expect(thread(page.getByTestId('pr-panel-conversation'), 'comment-9001').locator('.retained-comment')).toHaveCount(1)
  expect(pageErrors).toEqual([])
})

test('edits and deletes a comment of the user on an inline thread of the Changes tab', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page)

  const inline = changes.locator('[data-testid="inline-thread"][data-thread-id="file:src/cart.ts:40:9003"]')
  const finding = inline.locator('.retained-inline-comment').nth(0)
  const answer = inline.locator('.retained-inline-comment').nth(1)
  await answer.scrollIntoViewIfNeeded()
  await expect(finding.getByTestId('own-comment-actions')).toHaveCount(0)

  await answer.getByTestId('own-comment-edit').click()
  const text = answer.getByTestId('comment-composer-text')
  await expect(text).toHaveValue('Intended: the last code entered wins.')
  await text.fill('Intended: the last code entered wins, as the ticket asks.')
  await answer.getByTestId('comment-composer-submit').click()
  await expect(answer.getByTestId('comment-composer')).toHaveCount(0)
  await expect(answer.locator('.retained-inline-comment-body')).toHaveText('Intended: the last code entered wins, as the ticket asks.')
  await inline.screenshot({ path: `${SCREENSHOTS}/pr-own-comment-inline.png` })

  await answer.getByTestId('own-comment-delete').click()
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Delete' }).click()
  await expect(inline.locator('.retained-inline-comment')).toHaveCount(1)
  await expect(inline).not.toContainText('Intended: the last code entered wins')
})

test('offers no Edit and no Delete to a viewer', async ({ page }) => {
  await login(page)
  await actAs(page, 'victor')
  const conversation = await openConversation(page)

  await expect(thread(conversation, 'comment-9001').locator('.retained-comment')).toHaveCount(2)
  await expect(conversation.getByTestId('own-comment-actions')).toHaveCount(0)

  const changes = await openChanges(page)
  await expect(changes.locator('[data-testid="inline-thread"][data-thread-id="file:src/cart.ts:40:9003"]')).toBeVisible()
  await expect(changes.getByTestId('own-comment-actions')).toHaveCount(0)
})

test('shows the refusal of a comment of another account in the composer and in the thread', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page)
  const fixed = thread(conversation, 'file:src/discounts.ts:22:9010')
  const answer = fixed.locator('.retained-comment').nth(1)

  // A refused edit keeps the composer with the text and the reason.
  await forceNextWrite(page, 'not_own_comment')
  await answer.getByTestId('own-comment-edit').click()
  const editor = answer.getByTestId('comment-composer')
  await editor.getByTestId('comment-composer-text').fill('Fixed in the last push.')
  await editor.getByTestId('comment-composer-submit').click()
  await expect(editor.getByTestId('comment-composer-notice')).toContainText(NOT_OWN)
  await expect(editor.getByTestId('comment-composer-text')).toHaveValue('Fixed in the last push.')
  await expect(editor.getByTestId('comment-composer-submit')).toBeEnabled()
  await expect(conversation.getByTestId('conversation-add-comment')).toBeEnabled()
  await page.mouse.move(0, 0)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-own-comment-refused.png` })
  await editor.getByTestId('comment-composer-cancel').click()
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Discard' }).click()
  await expect(answer.locator('.retained-comment-body')).toContainText('Fixed in the last push: the percentage is checked now.')

  // A refused deletion keeps the comment and shows the reason in the thread.
  await forceNextWrite(page, 'not_own_comment')
  await answer.getByTestId('own-comment-delete').click()
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Delete' }).click()
  await expect(fixed.getByTestId('thread-action-notice')).toHaveText(NOT_OWN)
  await expect(fixed.locator('.retained-comment')).toHaveCount(2)
})
