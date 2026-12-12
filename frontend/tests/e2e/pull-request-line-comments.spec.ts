// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const GITHUB = { provider: 'github', host: 'https://github.com', repository: 'acme/storefront', number: '7' }
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }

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

// The mock keeps its pushes in the memory of the page, so a test that pushes does not load the page again afterwards.
async function push(page: Page, identity: Record<string, string>) {
  const status = await page.evaluate(async (query) =>
    (await fetch(`/api/__mock/pull-requests/view/push?${query}`, { method: 'POST' })).status, new URLSearchParams(identity).toString())
  expect(status).toBe(200)
}

async function openChanges(page: Page, identity: Record<string, string>, layout: 'line-by-line' | 'side-by-side' = 'line-by-line') {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...identity, clientId: '1', tab: 'changes' }))
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('browser-diff-section').first()).toBeVisible()
  await changes.getByTestId(`diff-mode-${layout}`).click()
  return changes
}

function section(changes: Locator, path: string) {
  return changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
}

/** The row of a line in the Unified layout: the new line, or with `old` the old line. */
function unifiedRow(file: Locator, line: number, old = false) {
  return file.locator('tr', { has: file.page().locator(old ? '.line-num1' : '.line-num2', { hasText: new RegExp(`^\\s*${line}\\s*$`) }) })
}

/** The row of a line in one side of the Split layout. */
function splitRow(file: Locator, side: 'old' | 'new', line: number) {
  return file.locator('.d2h-file-side-diff').nth(side === 'old' ? 0 : 1)
    .locator('tr', { has: file.page().locator('.d2h-code-side-linenumber', { hasText: new RegExp(`^\\s*${line}\\s*$`) }) })
}

async function commentOn(row: Locator) {
  await row.scrollIntoViewIfNeeded()
  await row.locator('.d2h-code-line-ctn').hover()
  await row.getByTestId('diff-line-comment').click()
}

/** Selects the code of the rows from `first` to `last` with the pointer, as a user drags over them. */
async function dragOver(page: Page, first: Locator, last: Locator) {
  await first.evaluate((row) => row.scrollIntoView({ block: 'center' }))
  const start = (await first.locator('.d2h-code-line-ctn').boundingBox())!
  const end = (await last.locator('.d2h-code-line-ctn').boundingBox())!
  await page.mouse.move(start.x + 1, start.y + start.height / 2)
  await page.mouse.down()
  await page.mouse.move(end.x + end.width - 2, end.y + end.height / 2, { steps: 8 })
  await page.mouse.up()
}

async function shot(target: Page | Locator, name: string) {
  await target.screenshot({ path: `${SCREENSHOTS}/${name}.png` })
}

/**
 * Takes a screenshot of the part of the diff pane that shows the target. Playwright scrolls an element into view for its
 * own screenshot, which moves the rows under the pointer and with them the button of the hovered line.
 */
async function shotInPlace(page: Page, target: Locator, name: string) {
  const box = (await target.boundingBox())!
  const pane = (await page.getByTestId('pr-panel-changes').getByTestId('browser-diff-scroll').boundingBox())!
  const top = Math.max(pane.y, box.y)
  const bottom = Math.min(pane.y + pane.height, box.y + box.height)
  const left = Math.max(pane.x, box.x)
  const right = Math.min(pane.x + pane.width, box.x + box.width)
  await page.screenshot({ path: `${SCREENSHOTS}/${name}.png`, clip: { x: left, y: top, width: right - left, height: bottom - top } })
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('comments on an added line in the Unified layout and on a removed line in the Split layout', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, AZURE_DEVOPS)
  await expect(page.getByTestId('pr-account')).toHaveText('alice')
  const cart = section(changes, 'src/cart.ts')

  // The button at the line number offers a comment on the line under the pointer.
  const added = unifiedRow(cart, 39)
  await added.scrollIntoViewIfNeeded()
  await added.locator('.d2h-code-line-ctn').hover()
  const button = added.getByTestId('diff-line-comment')
  await expect(button).toBeVisible()
  await expect(button).toHaveAttribute('aria-label', 'Comment on line 39')
  await shotInPlace(page, cart, 'line-button-unified')
  await button.click()

  // The composer opens below the line and takes the focus.
  const composer = cart.getByTestId('line-composer')
  await expect(composer).toHaveAttribute('data-line', '39')
  await expect(composer.getByTestId('line-composer-lines')).toHaveText('Line 39')
  await expect(composer.getByTestId('comment-composer-text')).toBeFocused()
  await composer.getByTestId('comment-composer-text').fill('Pass the subtotal once, **applyDiscount** reads the cart again.')
  await shotInPlace(page, cart, 'line-composer')
  await composer.getByTestId('comment-composer-submit').click()
  await expect(composer).toHaveCount(0)
  const posted = cart.getByTestId('inline-thread').filter({ hasText: 'Pass the subtotal once' })
  await expect(posted).toHaveAttribute('data-line', '39')
  await expect(posted.getByTestId('inline-thread-lines')).toHaveText('L39')
  await expect(posted.getByTestId('retained-comment-own')).toHaveText('You')

  // In the Split layout, a removed line takes a comment on the old side.
  await changes.getByTestId('diff-mode-side-by-side').click()
  const removed = splitRow(cart, 'old', 39)
  await removed.scrollIntoViewIfNeeded()
  await removed.locator('.d2h-code-line-ctn').hover()
  await expect(removed.getByTestId('diff-line-comment')).toHaveAttribute('aria-label', 'Comment on old line 39')
  await shotInPlace(page, cart, 'line-button-split')
  await removed.getByTestId('diff-line-comment').click()
  const oldComposer = cart.getByTestId('line-composer')
  await expect(oldComposer).toHaveAttribute('data-side', 'old')
  await expect(oldComposer.getByTestId('line-composer-lines')).toHaveText('Old line 39')
  await oldComposer.getByTestId('comment-composer-text').fill('The old version returned the subtotal without the discount.')
  await oldComposer.getByTestId('comment-composer-submit').click()
  await expect(oldComposer).toHaveCount(0)
  const oldThread = cart.locator('.d2h-file-side-diff').first().getByTestId('inline-thread').filter({ hasText: 'The old version returned' })
  await expect(oldThread).toHaveAttribute('data-old-line', '39')
  await expect(oldThread.getByTestId('inline-thread-lines')).toHaveText('Old L39')
  await removed.evaluate((row) => row.scrollIntoView({ block: 'center' }))
  await shotInPlace(page, cart, 'line-thread-old-side')
  // The thread of the old side stands beside the thread of the new side, and the rows below stay aligned.
  const tops = async () => Promise.all([oldThread, cart.locator('.d2h-file-side-diff').nth(1).getByTestId('inline-thread').filter({ hasText: 'An unknown code' })]
    .map(async (element) => Math.round((await element.boundingBox())!.y)))
  await expect.poll(async () => new Set(await tops()).size).toBe(1)
  const closing = await Promise.all([splitRow(cart, 'old', 40), splitRow(cart, 'new', 41)].map(async (element) => Math.round((await element.boundingBox())!.y)))
  expect(closing[0]).toBe(closing[1])

  // After a reload, both threads stand at their lines.
  await page.reload()
  await expect(section(changes, 'src/cart.ts').getByTestId('inline-thread').filter({ hasText: 'The old version returned' })).toHaveAttribute('data-old-line', '39')
  expect(pageErrors).toEqual([])
})

test('comments on a selection as a range on GitHub and on its last line on Forgejo', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  let changes = await openChanges(page, GITHUB)
  let discounts = section(changes, 'src/discounts.ts')

  // A selection with the pointer shows a button after its end.
  await dragOver(page, unifiedRow(discounts, 1), unifiedRow(discounts, 3))
  const selectionButton = page.getByTestId('diff-selection-comment')
  await expect(selectionButton).toBeVisible()
  await shot(page, 'line-selection-button')
  await selectionButton.click()

  const composer = discounts.getByTestId('line-composer')
  await expect(composer.getByTestId('line-composer-lines')).toHaveText('Lines 1 to 3')
  await expect(composer.getByTestId('line-composer-quote').locator('pre')).toHaveText('export interface DiscountCode {\n  code: string\n  percent: number')
  await expect(composer.getByTestId('comment-composer-note')).toHaveCount(0)
  await composer.getByTestId('comment-composer-text').fill('Name the unit of the percentage.')
  await composer.getByTestId('comment-composer-submit').click()
  const range = discounts.getByTestId('inline-thread').filter({ hasText: 'Name the unit of the percentage.' })
  await expect(range.getByTestId('inline-thread-lines')).toHaveText('L1–L3')
  await expect(range).toHaveAttribute('data-line', '3')
  await expect(range.locator('pre')).toContainText('export interface DiscountCode {')
  await range.evaluate((thread) => thread.scrollIntoView({ block: 'center' }))
  await shotInPlace(page, discounts, 'line-thread-range')

  // The location of the thread in the Conversation tab gives the lines of the range as the inline header does.
  await page.getByTestId('pr-tab-conversation').click()
  const listed = page.getByTestId('pr-panel-conversation').getByTestId('retained-thread').filter({ hasText: 'Name the unit of the percentage.' })
  await expect(listed.getByTestId('thread-location')).toHaveText('src/discounts.ts · L1–L3')

  // A right click inside the selection opens the menu at the pointer. A right click elsewhere leaves the context menu to
  // the browser.
  changes = await openChanges(page, FORGEJO)
  discounts = section(changes, 'src/discounts.ts')
  const menu = page.getByTestId('diff-selection-menu')
  await dragOver(page, unifiedRow(discounts, 1), unifiedRow(discounts, 3))
  await unifiedRow(discounts, 2).locator('.d2h-code-line-ctn').click({ button: 'right' })
  await expect(menu).toBeVisible()
  await unifiedRow(discounts, 6).locator('.d2h-code-line-ctn').click({ button: 'right' })
  await expect(menu).toHaveCount(0)

  // The ContextMenu key or Shift+F10 opens a menu at the selection.
  await dragOver(page, unifiedRow(discounts, 1), unifiedRow(discounts, 3))
  await page.keyboard.press('Shift+F10')
  await expect(menu.getByRole('menuitem')).toHaveText(['Copy', 'Add inline comment'])
  await expect(menu.getByTestId('diff-selection-copy')).toBeFocused()
  await shot(page, 'line-selection-menu')
  await page.keyboard.press('ArrowDown')
  await expect(menu.getByTestId('diff-selection-add-comment')).toBeFocused()
  await page.keyboard.press('Enter')

  const forgejo = discounts.getByTestId('line-composer')
  await expect(forgejo.getByTestId('line-composer-lines')).toHaveText('Lines 1 to 3')
  await expect(forgejo.getByTestId('comment-composer-note')).toHaveText('Forgejo anchors the comment on the last selected line and quotes the selection.')
  await forgejo.getByTestId('comment-composer-text').fill('Name the unit of the percentage.')
  await shot(forgejo, 'line-composer-selection')
  await forgejo.getByTestId('comment-composer-submit').click()
  const last = discounts.getByTestId('inline-thread').filter({ hasText: 'Name the unit of the percentage.' })
  await expect(last.getByTestId('inline-thread-lines')).toHaveText('L3')
  await expect(last.locator('pre')).toContainText('code: string')
  expect(pageErrors).toEqual([])
})

test('keeps the draft of a line after a push and posts it at the line in the new commits', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, GITHUB)
  const cart = section(changes, 'src/cart.ts')

  await commentOn(unifiedRow(cart, 40))
  const composer = cart.getByTestId('line-composer')
  await composer.getByTestId('comment-composer-text').fill('Round the discount before the subtraction.')
  await push(page, GITHUB)
  await composer.getByTestId('comment-composer-submit').click()

  await expect(composer.getByTestId('comment-composer-notice')).toContainText('The pull request has new commits. Load them, check the line and post again.')
  await expect(composer.getByTestId('comment-composer-text')).toHaveValue('Round the discount before the subtraction.')
  await shot(composer, 'line-composer-revision-changed')
  await composer.getByTestId('line-composer-load-new-commits').click()

  // Line 40 holds the same text in the new commits, so the composer stays at it and posts there.
  const moved = section(changes, 'src/cart.ts').getByTestId('line-composer')
  await expect(moved).toHaveAttribute('data-line', '40')
  await expect(moved.getByTestId('comment-composer-notice')).toHaveCount(0)
  await expect(moved.getByTestId('comment-composer-text')).toHaveValue('Round the discount before the subtraction.')
  await moved.getByTestId('comment-composer-submit').click()
  await expect(section(changes, 'src/cart.ts').getByTestId('inline-thread').filter({ hasText: 'Round the discount' })).toHaveAttribute('data-line', '40')
})

test('moves the draft of a line that the new commits changed to another line without a question', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, AZURE_DEVOPS)
  const cart = section(changes, 'src/cart.ts')

  // The closing brace is line 41 before the push and line 42 after it.
  await commentOn(unifiedRow(cart, 41))
  const composer = cart.getByTestId('line-composer')
  await composer.getByTestId('comment-composer-text').fill('Return early for an empty cart.')
  await push(page, AZURE_DEVOPS)
  await composer.getByTestId('comment-composer-submit').click()
  await composer.getByTestId('line-composer-load-new-commits').click()

  const unplaced = section(changes, 'src/cart.ts').getByTestId('line-composer-unplaced')
  await expect(unplaced.getByTestId('line-composer-lines')).toHaveText('Line 41 of the earlier revision')
  await expect(unplaced.getByTestId('comment-composer-notice')).toHaveText('The line is no longer part of the diff. Choose a line and post again.')
  await expect(unplaced.getByTestId('comment-composer-submit')).toBeDisabled()
  await shot(section(changes, 'src/cart.ts'), 'line-composer-line-removed')

  await commentOn(unifiedRow(section(changes, 'src/cart.ts'), 42))
  await expect(page.locator('.confirm-dialog')).toHaveCount(0)
  const placed = section(changes, 'src/cart.ts').getByTestId('line-composer')
  await expect(placed).toHaveAttribute('data-line', '42')
  await expect(placed.getByTestId('comment-composer-text')).toHaveValue('Return early for an empty cart.')
  await placed.getByTestId('comment-composer-submit').click()
  await expect(section(changes, 'src/cart.ts').getByTestId('inline-thread').filter({ hasText: 'Return early' })).toHaveAttribute('data-line', '42')
})

test('offers to load the changes again when the provider refuses the position of a comment', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, AZURE_DEVOPS)
  const discounts = section(changes, 'src/discounts.ts')

  await commentOn(unifiedRow(discounts, 5))
  const composer = discounts.getByTestId('line-composer')
  await composer.getByTestId('comment-composer-text').fill('Close the interface here.')
  await forceNextWrite(page, 'anchor_refused')
  await composer.getByTestId('comment-composer-submit').click()

  await expect(composer.getByTestId('comment-composer-notice'))
    .toContainText('Azure DevOps refused the comment on this line (HTTP 422). Load the changes again and choose the line.')
  // Loading the changes again reads the file list and the diff of the file.
  const reloadedDiff = page.waitForResponse((response) =>
    response.url().includes('/pull-requests/view/file-diff') && decodeURIComponent(response.url()).includes('src/discounts.ts'))
  await composer.getByTestId('line-composer-reload').click()
  await reloadedDiff
  await expect(composer.getByTestId('comment-composer-text')).toHaveValue('Close the interface here.')
  await composer.getByTestId('comment-composer-submit').click()
  await expect(discounts.getByTestId('inline-thread').filter({ hasText: 'Close the interface here.' })).toHaveAttribute('data-line', '5')
})

test('replies and sets a status in an inline thread and keeps a reviewed file with a draft open', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, AZURE_DEVOPS)
  const cart = section(changes, 'src/cart.ts')

  const inline = cart.locator('[data-testid="inline-thread"][data-thread-id="file:src/cart.ts:40:9003"]')
  await inline.getByTestId('thread-reply').click()
  await inline.getByTestId('comment-composer-text').fill('Agreed, the last code wins.')
  await inline.getByTestId('comment-composer-submit').click()
  await expect(inline.locator('.retained-inline-comment').last()).toContainText('Agreed, the last code wins.')
  await inline.getByTestId('thread-status-menu').click()
  await inline.getByTestId('thread-status-choice').filter({ hasText: 'Won\'t fix' }).click()
  await expect(inline.getByTestId('thread-status-menu')).toContainText('Won\'t fix')

  // A file with a draft on one of its lines stays open when the user marks it as reviewed.
  const discounts = section(changes, 'src/discounts.ts')
  await commentOn(unifiedRow(discounts, 2))
  await discounts.getByTestId('line-composer').getByTestId('comment-composer-text').fill('Keep the codes in upper case.')
  await discounts.getByTestId('review-mark-checkbox').click()
  await expect(discounts.getByTestId('diff-file-reviewed')).toHaveText('Reviewed')
  await expect(discounts).not.toHaveAttribute('data-collapsed', '')
  await discounts.getByTestId('comment-composer-cancel').click()
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Discard' }).click()
  await expect(discounts).toHaveAttribute('data-collapsed', '')
})

test('keeps the comment field inside the diff pane beside a long line of code, also after a change of the tab', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const changes = await openChanges(page, AZURE_DEVOPS)
  const cart = section(changes, 'src/cart.ts')
  // No file of the mock has a line that is wider than the pane, so the test makes one longer.
  await unifiedRow(cart, 39).locator('.d2h-code-line-ctn').evaluate((code) => { code.textContent = 'const total = subtotal; '.repeat(40) })
  await commentOn(unifiedRow(cart, 40))
  const composer = cart.getByTestId('line-composer')
  await composer.getByTestId('comment-composer-text').fill('The line above is too long.')

  const expectInsidePane = async () => {
    const pane = (await changes.getByTestId('browser-diff-scroll').boundingBox())!
    for (const part of [composer, composer.getByTestId('comment-composer-text'), composer.getByTestId('comment-composer-submit')]) {
      const box = (await part.boundingBox())!
      expect(box.x).toBeGreaterThanOrEqual(pane.x)
      expect(box.x + box.width).toBeLessThanOrEqual(pane.x + pane.width + 1)
    }
  }
  await expectInsidePane()
  await shotInPlace(page, cart, 'line-composer-long-line')

  await page.getByTestId('pr-tab-conversation').click()
  await page.getByTestId('pr-tab-changes').click()
  await expect(composer).toBeVisible()
  await expectInsidePane()
})

test('offers no comments on lines to a viewer and points from a comparison to all changes', async ({ page }) => {
  await login(page)
  await actAs(page, 'victor')
  let changes = await openChanges(page, FORGEJO)
  await expect(page.getByTestId('pr-account')).toHaveText('Read only')
  const viewerRow = unifiedRow(section(changes, 'src/cart.ts'), 40)
  await viewerRow.locator('.d2h-code-line-ctn').hover()
  await expect(viewerRow.getByTestId('diff-line-comment')).toHaveCount(0)

  // After a push, the changes since the last ProPR review hold the file of the push.
  await actAs(page, 'alice')
  changes = await openChanges(page, FORGEJO)
  await push(page, FORGEJO)
  await changes.getByTestId('changes-comparison').selectOption('lastReview')
  await expect(changes.getByTestId('browser-diff-section')).toHaveCount(1)
  const hint = changes.getByTestId('changes-line-comments-hint')
  await expect(hint).toHaveText('Switch to All changes to comment on lines.')
  const row = unifiedRow(section(changes, 'src/cart.ts'), 40)
  await row.locator('.d2h-code-line-ctn').hover()
  await expect(row.getByTestId('diff-line-comment')).toHaveCount(0)
  await shot(page, 'line-comments-comparison-hint')
  await hint.getByTestId('changes-line-comments-all').click()
  await expect(hint).toHaveCount(0)
  await expect(changes.getByTestId('changes-comparison')).toHaveValue('all')
})
