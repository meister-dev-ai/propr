// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const FORGEJO_SHIPPING = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '44' }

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

// The mock login signs in as the administrator, so the action mocks act for alice, and the list shows the pull requests
// that the batch actions merge.
async function prepare(page: Page, role: 'clientUser' | 'clientAdministrator' = 'clientUser') {
  await login(page)
  await mockRequest(page, '/api/__mock/pull-requests/view/comment-user?name=alice')
  await mockRequest(page, `/api/__mock/pull-requests/view/action-role?role=${role}`)
  await mockRequest(page, '/api/__mock/pull-requests/batch-rows?enabled=true')
  await page.goto('/pull-requests')
  await expect(page.getByTestId('pull-request-row').first()).toBeVisible()
}

function row(page: Page, title: string): Locator {
  return page.getByTestId('pull-request-row').filter({ hasText: title })
}

async function select(page: Page, titles: string[]) {
  for (const title of titles) await row(page, title).getByTestId('pull-request-select').check()
}

// The mock service worker answers the requests of the page, so Playwright sees no body of a request. The page records
// the body of every merge and close request, holds the requests while the test takes the screenshots of the progress,
// and answers the merge of one pull request with the throttled refusal of ProPR, which the mock API does not simulate.
async function recordActions(page: Page) {
  await page.addInitScript(() => {
    const bodies: Array<{ path: string; body: unknown }> = []
    let gate: Promise<void> | null = null
    let open: (() => void) | null = null
    let throttled: { number: string; seconds: number } | null = null
    const original = window.fetch.bind(window)
    Object.assign(window, {
      actionBodies: bodies,
      holdActions: () => { gate = new Promise<void>((resolve) => { open = resolve }) },
      releaseActions: () => { gate = null; open?.() },
      throttleActions: (number: string, seconds: number) => { throttled = { number, seconds } },
    })
    window.fetch = async (input, init) => {
      if (input instanceof Request && input.method === 'POST' && /\/pull-requests\/view\/(merge|close)$/.test(new URL(input.url).pathname)) {
        const url = new URL(input.url)
        const text = await input.clone().text()
        bodies.push({ path: url.pathname + url.search, body: text ? JSON.parse(text) : null })
        if (gate) await gate
        if (throttled && url.searchParams.get('number') === throttled.number) {
          const refusal = { error: 'Forgejo limits the requests of your token. Try again after the wait.', code: 'throttled', retryAfterSeconds: throttled.seconds, providerStatus: 429 }
          return new Response(JSON.stringify(refusal), { status: 429, headers: { 'Content-Type': 'application/json' } })
        }
      }
      return original(input, init)
    }
  })
}

async function actionBodies(page: Page): Promise<Array<{ path: string; body: unknown }>> {
  return page.evaluate(() => (window as unknown as { actionBodies: Array<{ path: string; body: unknown }> }).actionBodies)
}

// Takes a screenshot of the page at 1600 and at 1280 px.
async function shootBothWidths(page: Page, name: string) {
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the pull request list.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|gitlab\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
  await recordActions(page)
})

test('merges three pull requests of two clients, reports the one that received a commit, and merges it after a refresh', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await prepare(page)

  await select(page, ['Wait for the author: retry payment webhooks', 'Show the shipping costs in the cart', 'Link the status page in the footer'])
  const toolbar = page.getByTestId('pr-batch-toolbar')
  await expect(toolbar.getByTestId('pr-batch-count')).toHaveText('3 selected')
  await expect(toolbar.getByTestId('pr-batch-bypass')).toHaveCount(0)
  await shootBothWidths(page, 'pr-batch-toolbar')

  await toolbar.getByTestId('pr-batch-merge').click()
  const dialog = page.getByTestId('pr-batch-dialog')
  await expect(dialog.getByTestId('pr-batch-title')).toHaveText('Merge 3 pull requests')
  const rows = dialog.getByTestId('pr-batch-row')
  await expect(rows.getByTestId('pr-batch-row-title')).toHaveText([
    'Wait for the author: retry payment webhooks with backoff',
    'Show the shipping costs in the cart',
    'Link the status page in the footer',
  ])
  await expect(rows.getByTestId('pr-batch-row-client')).toHaveText(['Acme Corp', 'Acme Corp', 'Umbrella Corp'])
  await expect(rows.nth(1).getByTestId('pr-batch-row-head')).toHaveText('Head e4f5a6b')
  await shootBothWidths(page, 'pr-batch-confirm')
  // bob pushes to #44 while the confirmation is open, so the head that the batch sends for #44 is outdated.
  await mockRequest(page, `/api/__mock/pull-requests/view/push?${new URLSearchParams(FORGEJO_SHIPPING)}`)

  await page.evaluate(() => (window as unknown as { holdActions: () => void }).holdActions())
  await dialog.getByTestId('pr-batch-run').click()
  await expect(dialog.getByTestId('pr-batch-progress')).toHaveText('Merging #39 · 1 of 3')
  await expect(dialog.getByTestId('pr-batch-stop')).toBeVisible()
  await shootBothWidths(page, 'pr-batch-progress')
  await page.evaluate(() => (window as unknown as { releaseActions: () => void }).releaseActions())

  await expect(dialog.getByTestId('pr-batch-summary')).toHaveText('2 merged · 1 not changed')
  await expect(rows.getByTestId('pr-batch-row-status')).toHaveText(['Merged', 'Not changed', 'Merged'])
  await expect(rows.nth(1).getByTestId('pr-batch-row-message')).toContainText('revision_changed')
  await shootBothWidths(page, 'pr-batch-summary')

  // Each merge carries the head commit of the list and no option, so the repository defaults apply.
  const bodies = await actionBodies(page)
  expect(bodies.map((entry) => entry.path.split('?')[0])).toEqual([
    '/api/clients/1/pull-requests/view/merge',
    '/api/clients/1/pull-requests/view/merge',
    '/api/clients/3/pull-requests/view/merge',
  ])
  expect(bodies.map((entry) => entry.body)).toEqual([
    { headSha: 'beefcabdc49cb31c3a555e3a2588251086f81b92' },
    { headSha: 'e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3' },
    { headSha: 'a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5' },
  ])

  // #44 stays selected, and the focus returns to the button that opened the dialog.
  await dialog.getByTestId('pr-batch-done').click()
  await expect(dialog).toHaveCount(0)
  await expect(row(page, 'Wait for the author: retry payment webhooks')).toHaveCount(0)
  await expect(row(page, 'Link the status page in the footer')).toHaveCount(0)
  await expect(toolbar.getByTestId('pr-batch-count')).toHaveText('1 selected')
  await expect(toolbar.getByTestId('pr-batch-merge')).toBeFocused()

  // After a refresh, the list holds the head of the push, and the second attempt merges #44.
  await page.getByTestId('pull-requests-refresh').click()
  await expect(page.getByTestId('pull-requests-refresh')).toHaveText('Refresh')
  await expect(row(page, 'Show the shipping costs in the cart').getByTestId('pull-request-select')).toBeChecked()
  await toolbar.getByTestId('pr-batch-merge').click()
  await expect(dialog.getByTestId('pr-batch-title')).toHaveText('Merge 1 pull request')
  await dialog.getByTestId('pr-batch-run').click()
  await expect(dialog.getByTestId('pr-batch-summary')).toHaveText('1 merged')
  expect((await actionBodies(page)).map((entry) => entry.body).at(-1)).toEqual({ headSha: 'e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b900000001' })

  // The batch changed every selected pull request, so the toolbar is gone, and the focus moves to the checkbox of the
  // table header.
  await dialog.getByTestId('pr-batch-done').click()
  await expect(page.getByTestId('pr-batch-toolbar')).toHaveCount(0)
  await expect(row(page, 'Show the shipping costs in the cart')).toHaveCount(0)
  await expect(page.getByTestId('pull-requests-select-all')).toBeFocused()
  expect(pageErrors).toEqual([])
})

test('ends the batch at a throttled refusal and shows when the remaining pull requests can start', async ({ page }) => {
  await prepare(page)
  await page.evaluate(() => (window as unknown as { throttleActions: (number: string, seconds: number) => void }).throttleActions('44', 30))
  await select(page, ['Wait for the author: retry payment webhooks', 'Show the shipping costs in the cart', 'Link the status page in the footer'])
  await page.getByTestId('pr-batch-merge').click()
  const dialog = page.getByTestId('pr-batch-dialog')
  await dialog.getByTestId('pr-batch-run').click()

  await expect(dialog.getByTestId('pr-batch-summary')).toHaveText('1 merged · 1 not changed · 1 not started')
  const rows = dialog.getByTestId('pr-batch-row')
  await expect(rows.getByTestId('pr-batch-row-status')).toHaveText(['Merged', 'Not changed', 'Not started'])
  await expect(rows.nth(1).getByTestId('pr-batch-row-message')).toHaveText('throttled Forgejo limits the requests of your token. Try again after the wait.')
  await expect(dialog.getByTestId('pr-batch-wait')).toContainText('refused #44, so ProPR stopped the batch. Wait 30 seconds, until ')
  await shootBothWidths(page, 'pr-batch-throttle-summary')
  expect((await actionBodies(page)).length).toBe(2)

  await dialog.getByTestId('pr-batch-done').click()
  await expect(page.getByTestId('pr-batch-count')).toHaveText('2 selected')
})

test('completes two Azure DevOps pull requests with a bypass of branch policies and one reason', async ({ page }) => {
  await prepare(page)
  await select(page, ['Show the pull requests of all clients in one list', 'Group the pull requests by repository'])
  const toolbar = page.getByTestId('pr-batch-toolbar')
  await expect(toolbar.getByTestId('pr-batch-merge')).toHaveText('Complete')
  // As a Client user, alice is not offered the bypass.
  await expect(toolbar.getByTestId('pr-batch-bypass')).toHaveCount(0)

  await mockRequest(page, '/api/__mock/pull-requests/view/action-role?role=clientAdministrator')
  await page.reload()
  await select(page, ['Show the pull requests of all clients in one list', 'Group the pull requests by repository'])
  await expect(toolbar.getByTestId('pr-batch-bypass')).toBeVisible()
  await shootBothWidths(page, 'pr-batch-bypass-toolbar')

  await toolbar.getByTestId('pr-batch-bypass').click()
  const dialog = page.getByTestId('pr-batch-dialog')
  await expect(dialog.getByTestId('pr-batch-title')).toHaveText('Complete 2 pull requests with a bypass of branch policies')
  await expect(dialog.getByTestId('pr-batch-run')).toBeDisabled()
  await dialog.getByTestId('pr-batch-bypass-reason').fill('The release needs both changes today; the build policy is broken.')
  await shootBothWidths(page, 'pr-batch-bypass-confirm')
  await dialog.getByTestId('pr-batch-run').click()

  await expect(dialog.getByTestId('pr-batch-summary')).toHaveText('2 completed')
  await expect(dialog.getByTestId('pr-batch-row-status')).toHaveText(['Completed', 'Completed'])
  await shootBothWidths(page, 'pr-batch-bypass-summary')
  const bodies = await actionBodies(page)
  expect(bodies.map((entry) => entry.body)).toEqual([
    { headSha: '9f8e7d6a826cb48c6c49457f89c86a7b9e6219fb', bypassPolicies: true, bypassReason: 'The release needs both changes today; the build policy is broken.' },
    { headSha: 'b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6', bypassPolicies: true, bypassReason: 'The release needs both changes today; the build policy is broken.' },
  ])
})

test('closes a draft and an open pull request in one batch after the merge was refused for the draft', async ({ page }) => {
  await prepare(page)
  await select(page, ['Move invoice numbering into the ledger service', 'Round the discount to cents'])
  const toolbar = page.getByTestId('pr-batch-toolbar')
  await expect(toolbar.getByTestId('pr-batch-merge')).toBeDisabled()
  await expect(toolbar.getByTestId('pr-batch-message')).toHaveText('Merge is not possible while a draft is selected. Clear the drafts from the selection.')
  await shootBothWidths(page, 'pr-batch-close-toolbar')

  await toolbar.getByTestId('pr-batch-close').click()
  const dialog = page.getByTestId('pr-batch-dialog')
  await expect(dialog.getByTestId('pr-batch-title')).toHaveText('Close 2 pull requests')
  await expect(dialog.getByTestId('pr-batch-intro')).toHaveText('ProPR closes each pull request in this order without merging it. You can reopen them later.')
  await expect(dialog.getByTestId('pr-batch-row-client')).toHaveCount(0)
  await shootBothWidths(page, 'pr-batch-close-confirm')
  await dialog.getByTestId('pr-batch-run').click()

  await expect(dialog.getByTestId('pr-batch-summary')).toHaveText('2 closed')
  await shootBothWidths(page, 'pr-batch-close-summary')
  await dialog.getByTestId('pr-batch-done').click()
  await expect(page.getByTestId('pr-batch-toolbar')).toHaveCount(0)
  await expect(page.getByTestId('pull-requests-select-all')).toBeFocused()

  await page.getByTestId('pull-requests-state-closed').click()
  await expect(row(page, 'Round the discount to cents').locator('.state-badge')).toHaveText('Closed')
  await expect(row(page, 'Move invoice numbering into the ledger service').locator('.state-badge')).toHaveText('Closed')
})
