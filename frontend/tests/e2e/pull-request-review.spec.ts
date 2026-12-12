// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const CART_THREAD = 'file:src/cart.ts:40:9003'

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  // The mock login signs in as the administrator, so the comment mocks act for the persona that this request chooses.
  await mock(page, 'comment-user?name=alice')
}

async function mock(page: Page, path: string) {
  expect(await page.evaluate(async (target) => (await fetch(`/api/__mock/pull-requests/view/${target}`, { method: 'POST' })).status, path)).toBe(200)
}

async function open(page: Page, tab: 'conversation' | 'changes') {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...AZURE_DEVOPS, clientId: '1', tab }))
  const panel = page.getByTestId(`pr-panel-${tab}`)
  // The development server compiles the view at the first visit.
  await expect(tab === 'changes' ? panel.getByTestId('browser-diff-section').first() : panel.getByTestId('retained-thread').first()).toBeVisible({ timeout: 30_000 })
  return panel
}

const thread = (page: Page, id: string) => page.getByTestId('pr-panel-conversation').locator(`[data-testid="retained-thread"][data-thread-id="${id}"]`)
const bar = (page: Page) => page.getByTestId('review-bar')

async function addGeneral(panel: Locator, text: string) {
  await panel.getByTestId('conversation-add-comment').click()
  const composer = panel.getByTestId('conversation-stream').getByTestId('comment-composer').first()
  await composer.getByTestId('comment-composer-text').fill(text)
  await composer.getByTestId('comment-composer-review').click()
  await expect(composer).toHaveCount(0)
}

async function commentOnLine(panel: Locator, line: number) {
  const cart = panel.locator('[data-testid="browser-diff-section"][data-diff-file-path="src/cart.ts"]')
  const row = cart.locator('tr', { has: panel.page().locator('.line-num2', { hasText: new RegExp(`^\\s*${line}\\s*$`) }) })
  await row.scrollIntoViewIfNeeded()
  await row.locator('.d2h-code-line-ctn').hover()
  await row.getByTestId('diff-line-comment').click()
  return cart
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  test.slow()
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('collects comments of both tabs as drafts and submits them together with a vote', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  const changes = await open(page, 'changes')
  await changes.getByTestId('diff-mode-line-by-line').click()

  // Without a review, the composer posts with its main button and offers to start a review.
  const cart = await commentOnLine(changes, 39)
  const composer = cart.getByTestId('line-composer')
  await expect(composer.getByTestId('comment-composer-submit')).toHaveText('Post comment')
  await expect(composer.getByTestId('comment-composer-review')).toHaveText('Start a review')
  await composer.getByTestId('comment-composer-text').fill('Pass the **subtotal** once.')
  await composer.screenshot({ path: `${SCREENSHOTS}/review-start.png` })
  await composer.getByTestId('comment-composer-review').click()
  await expect(composer).toHaveCount(0)
  const lineDraft = cart.getByTestId('review-draft')
  await expect(lineDraft.getByTestId('review-draft-badge')).toHaveText('Draft')
  await expect(lineDraft.locator('strong')).toHaveText('subtotal')
  await expect(bar(page).getByTestId('review-bar-count')).toHaveText('Your review has 1 draft.')
  await page.screenshot({ path: `${SCREENSHOTS}/review-line-draft.png` })

  // With an active review, the main button and Ctrl+Enter add to the review.
  await page.getByTestId('pr-tab-conversation').click()
  const conversation = page.getByTestId('pr-panel-conversation')
  const cartThread = thread(page, CART_THREAD)
  await cartThread.getByTestId('thread-reply').click()
  await expect(cartThread.getByTestId('comment-composer-review')).toHaveText('Add to review')
  await expect(cartThread.getByTestId('comment-composer-submit')).toHaveText('Post now')
  await cartThread.getByTestId('comment-composer-text').fill('The last code wins.')
  await cartThread.screenshot({ path: `${SCREENSHOTS}/review-reply-composer.png` })
  await cartThread.getByTestId('comment-composer-text').press('Control+Enter')
  await expect(cartThread.getByTestId('review-draft')).toContainText('The last code wins.')
  await addGeneral(conversation, 'Good work overall.')
  await expect(conversation.getByTestId('conversation-drafts').getByTestId('review-draft')).toContainText('Good work overall.')
  await cartThread.scrollIntoViewIfNeeded()
  await page.screenshot({ path: `${SCREENSHOTS}/review-conversation.png` })

  // The drafts stay after a reload, and one of them can be edited.
  await page.reload()
  await expect(bar(page).getByTestId('review-bar-count')).toHaveText('Your review has 3 drafts.')
  const reply = cartThread.getByTestId('review-draft')
  await reply.getByTestId('review-draft-edit').click()
  await reply.getByTestId('comment-composer-text').fill('The last code wins, as in the checkout.')
  await reply.getByTestId('comment-composer-submit').click()
  await expect(reply.getByTestId('review-draft-body')).toHaveText('The last code wins, as in the checkout.')

  await page.getByTestId('review-open-submit').click()
  const dialog = page.getByTestId('review-submit-dialog')
  await expect(dialog.getByTestId('review-draft-place')).toHaveText(['src/cart.ts, line 39', 'Reply to a thread', 'General comment'])
  await dialog.getByTestId('review-vote').selectOption('approve')
  await expect(dialog.getByTestId('review-submit')).toHaveText('Post 3 comments')
  await page.screenshot({ path: `${SCREENSHOTS}/review-dialog.png` })
  await dialog.getByTestId('review-submit').click()

  await expect(dialog).toHaveCount(0)
  await expect(bar(page)).toHaveCount(0)
  await expect(page.getByTestId('review-draft')).toHaveCount(0)
  await expect(cartThread.locator('.retained-comment').last()).toContainText('The last code wins, as in the checkout.')
  await expect(conversation.getByTestId('retained-thread').filter({ hasText: 'Good work overall.' })).toHaveCount(1)
  await expect(conversation.getByTestId('retained-thread').filter({ hasText: 'Pass the subtotal once.' })).toHaveCount(1)
  await expect(page.getByTestId('pr-vote-main')).toContainText('Approved')
  expect(pageErrors).toEqual([])
})

test('keeps refused and unconfirmed drafts with their reason and casts no vote', async ({ page }) => {
  await login(page)
  const conversation = await open(page, 'conversation')
  await addGeneral(conversation, 'First remark.')
  await addGeneral(conversation, 'Second remark.')
  await mock(page, 'comment-outcome?code=write_unconfirmed')

  await page.getByTestId('review-open-submit').click()
  const dialog = page.getByTestId('review-submit-dialog')
  await dialog.getByTestId('review-vote').selectOption('approve')
  await dialog.getByTestId('review-submit').click()

  await expect(dialog.getByTestId('review-submit-notice')).toHaveText('ProPR posted 1 comment. 1 comment stays in your review.')
  const left = dialog.getByTestId('review-draft')
  await expect(left).toHaveCount(1)
  await expect(left.getByTestId('review-draft-badge')).toHaveText('Not confirmed')
  await expect(dialog.getByTestId('review-submit')).toBeDisabled()
  await page.screenshot({ path: `${SCREENSHOTS}/review-unconfirmed.png` })

  await left.getByTestId('review-draft-post').click()
  await expect(dialog).toHaveCount(0)
  await expect(conversation.getByTestId('retained-thread').filter({ hasText: 'First remark.' })).toHaveCount(1)
  await expect(bar(page)).toHaveCount(0)
  // The submission and the later post have ended, so a vote would be visible by now.
  await expect(page.getByTestId('pr-vote-main')).not.toContainText('Approved')
})

test('waits for an open edit before it submits, and leaves a draft of another window in the review', async ({ page, context }) => {
  await login(page)
  const conversation = await open(page, 'conversation')
  await addGeneral(conversation, 'First remark.')
  await page.getByTestId('review-open-submit').click()
  const dialog = page.getByTestId('review-submit-dialog')
  await dialog.getByTestId('review-draft-edit').click()
  await expect(dialog.getByTestId('review-submit')).toBeDisabled()
  await expect(dialog.getByTestId('review-submit-notice')).toHaveText('Save or cancel the open edit of a draft first.')
  await dialog.getByTestId('comment-composer-cancel').click()
  await expect(dialog.getByTestId('review-submit')).toBeEnabled()

  // The windows of a browser share the session, so the second one needs no login.
  const other = await context.newPage()
  await addGeneral(await open(other, 'conversation'), 'From another window.')
  await other.close()
  await dialog.getByTestId('review-submit').click()

  await expect(dialog.getByTestId('review-submit-notice')).toHaveText('ProPR posted 1 comment. 1 comment stays in your review.')
  await expect(dialog.getByTestId('review-draft-body')).toHaveText('From another window.')
})

test('offers a general comment for lines that a push changed, and discards a review after a question', async ({ page }) => {
  await login(page)
  const changes = await open(page, 'changes')
  await changes.getByTestId('diff-mode-line-by-line').click()
  const cart = await commentOnLine(changes, 39)
  await cart.getByTestId('comment-composer-text').fill('Pass the subtotal once.')
  await cart.getByTestId('comment-composer-review').click()
  await expect(cart.getByTestId('review-draft')).toHaveCount(1)
  await mock(page, `push?${new URLSearchParams(AZURE_DEVOPS)}`)

  await page.getByTestId('review-open-submit').click()
  const dialog = page.getByTestId('review-submit-dialog')
  await dialog.getByTestId('review-submit').click()
  const draft = dialog.getByTestId('review-draft')
  await expect(draft.getByTestId('review-draft-message')).toContainText('The lines of this comment changed')
  await page.screenshot({ path: `${SCREENSHOTS}/review-outdated.png` })
  await draft.getByTestId('review-draft-general').click()
  await expect(draft.getByTestId('review-draft-place')).toHaveText('General comment')
  await expect(draft.getByTestId('review-draft-message')).toHaveCount(0)
  await dialog.getByTestId('review-submit-cancel').click()

  await page.getByTestId('review-discard').click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Keep the drafts' }).click()
  await expect(bar(page)).toBeVisible()
  await page.getByTestId('review-discard').click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Discard' }).click()
  await expect(bar(page)).toHaveCount(0)
})
