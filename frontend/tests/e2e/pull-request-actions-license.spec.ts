// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }
const NOT_IN_LICENSE = "This installation's license does not cover pull request actions. A license that includes them is required."

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

async function mockRequest(page: Page, path: string) {
  const status = await page.evaluate(async (target) => (await fetch(target, { method: 'POST' })).status, path)
  expect(status).toBe(200)
}

// The mock login signs in as the administrator, so the comment and action mocks act for alice, who holds the role Client
// user and a personal token for every mock host that this spec opens. The license of the mock installation does not
// include the capability pull-request-actions, so the hub reads the pull requests and leaves out every comment control and
// every pull request action. The session reads the capabilities at the start of the app, so the pages open after the
// switch.
async function prepare(page: Page) {
  await login(page)
  await mockRequest(page, '/api/__mock/pull-requests/view/comment-user?name=alice')
  await mockRequest(page, '/api/__mock/pull-requests/batch-rows?enabled=true')
  await mockRequest(page, '/api/__mock/pull-requests/actions-license?enabled=false')
}

/** Checks that none of the controls with these test identifiers is on the page. */
async function expectAbsent(scope: Page | Locator, ...testIds: string[]) {
  for (const testId of testIds) await expect(scope.getByTestId(testId)).toHaveCount(0)
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the pull request hub.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('lists the pull requests with their filters and reviews, without checkboxes and batch actions', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await prepare(page)
  await page.goto('/pull-requests')

  await expect(page.getByTestId('pull-request-row').filter({ hasText: 'Show the shipping costs in the cart' })).toBeVisible()
  await expectAbsent(page, 'pull-requests-select-all', 'pull-request-select', 'pr-batch-toolbar')
  await expect(page.getByText(NOT_IN_LICENSE)).toHaveCount(0)
  await expect(page.getByTestId('pull-request-title').first()).toHaveAttribute('href', /\/pull-requests\/view/)
  await expect(page.getByTestId('pull-requests-filters')).toBeVisible()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-unlicensed-list.png` })

  expect(pageErrors).toEqual([])
})

test('shows the header, the conversation and the changes of a pull request without comment controls and actions', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await prepare(page)
  const read = page.waitForResponse((response) => response.url().includes('/pull-requests/view/comment-access') && response.ok())
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...AZURE_DEVOPS, clientId: '1' }))
  await read

  // The header keeps the readiness of the pull request.
  await expect(page.getByTestId('pr-view-title')).toBeVisible()
  await expect(page.getByTestId('pr-readiness-summary')).toBeVisible()
  await expectAbsent(page, 'pr-vote-control', 'pr-merge-control', 'pr-account')

  // The More actions menu keeps the block of automatic reviews of a client administrator, which belongs to the reviews
  // of ProPR.
  const menu = page.locator('.pr-actions-menu')
  await menu.locator('.overflow-menu-trigger').click()
  await expect(menu.locator('.overflow-menu-list')).toContainText('Block PR')
  await expectAbsent(menu, 'pr-state-action')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-unlicensed-menu.png` })
  await page.keyboard.press('Escape')

  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.getByTestId('retained-thread').first()).toBeVisible()
  await expectAbsent(conversation, 'conversation-add-comment', 'thread-reply', 'thread-status-menu', 'comment-composer')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-unlicensed-view.png` })

  await page.getByTestId('pr-tab-changes').click()
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('browser-diff-section').first()).toBeVisible()
  await changes.getByTestId('diff-mode-line-by-line').click()
  const cart = changes.locator('[data-testid="browser-diff-section"][data-diff-file-path="src/cart.ts"]')
  const row = cart.locator('tr', { has: page.locator('.line-num2', { hasText: /^\s*39\s*$/ }) })
  await row.scrollIntoViewIfNeeded()
  await row.locator('.d2h-code-line-ctn').hover()
  await expectAbsent(changes, 'diff-line-comment', 'changes-line-comments-hint', 'line-composer')
  await expect(page.getByText(NOT_IN_LICENSE)).toHaveCount(0)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-unlicensed-changes.png` })

  expect(pageErrors).toEqual([])
})

test('offers no Edit and Delete on the comments of the user', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await prepare(page)
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...FORGEJO, clientId: '1' }))

  const conversation = page.getByTestId('pr-panel-conversation')
  const answer = conversation.locator('[data-thread-id="comment-9001"]').locator('.retained-comment').nth(1)
  await expect(answer.getByTestId('retained-comment-own')).toHaveText('You')
  await expectAbsent(conversation, 'own-comment-edit', 'own-comment-delete', 'comment-composer')

  expect(pageErrors).toEqual([])
})
