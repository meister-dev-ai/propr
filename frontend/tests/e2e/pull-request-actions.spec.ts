// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS_QUEUED = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1201' }
const AZURE_DEVOPS_BLOCKED = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const GITHUB_HANDBOOK = { provider: 'github', host: 'https://github.com', repository: 'acme/handbook', number: '9' }
const GITLAB = { provider: 'gitLab', host: 'https://gitlab.com', repository: '402', number: '5' }
const GITLAB_WITHOUT_TOKEN = { provider: 'gitLab', host: 'https://gitlab.example.com', repository: '301', number: '12' }
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '39' }
const FORGEJO_DRAFT = { provider: 'forgejo', host: 'https://git.example.com', repository: '8', number: '15' }

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

// The mock login signs in as the administrator, so the comment, vote and merge mocks act for the persona that this
// request chooses.
async function actAs(page: Page, name: 'alice' | 'victor') {
  const status = await page.evaluate(async (persona) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-user?name=${persona}`, { method: 'POST' })).status, name)
  expect(status).toBe(200)
}

// Gives alice the role Client administrator through a membership, which a bypass of branch policies needs.
async function makeAdministrator(page: Page) {
  const status = await page.evaluate(async () =>
    (await fetch('/api/__mock/pull-requests/view/action-role?role=clientAdministrator', { method: 'POST' })).status)
  expect(status).toBe(200)
}

async function push(page: Page, identity: Record<string, string>) {
  return page.evaluate(async (query) => {
    const response = await fetch(`/api/__mock/pull-requests/view/push?${new URLSearchParams(query)}`, { method: 'POST' })
    return ((await response.json()) as { revision: { headSha: string } }).revision.headSha
  }, identity)
}

// The mock service worker answers the requests of the page, so Playwright sees no body of a request. The page records
// the body of every merge request that it sends instead.
async function recordMerges(page: Page) {
  await page.addInitScript(() => {
    const bodies: unknown[] = []
    const original = window.fetch.bind(window)
    Object.assign(window, { mergeBodies: bodies })
    window.fetch = async (input, init) => {
      if (input instanceof Request && input.method === 'POST' && new URL(input.url).pathname.endsWith('/pull-requests/view/merge')) {
        bodies.push(JSON.parse(await input.clone().text()))
      }
      return original(input, init)
    }
  })
}

async function lastMerge(page: Page): Promise<unknown> {
  return page.evaluate(() => (window as unknown as { mergeBodies: unknown[] }).mergeBodies.at(-1) ?? null)
}

async function openView(page: Page, identity: Record<string, string>) {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...identity, clientId: '1' }))
  await expect(page.getByTestId('pr-view-title')).toBeVisible()
  // The account appears once ProPR has read the access for actions. A closed pull request without checks has no readiness
  // to show, so the helper does not wait for it.
  await expect(page.getByTestId('pr-account')).toBeVisible()
}

async function openDialog(page: Page) {
  await page.getByTestId('pr-merge-button').click()
  const dialog = page.getByTestId('pr-merge-dialog')
  await expect(dialog).toBeVisible()
  await expect(dialog.getByTestId('pr-merge-checking')).toHaveCount(0)
  return dialog
}

async function openMenu(page: Page) {
  await page.locator('.pr-actions-menu .overflow-menu-trigger').click()
  const menu = page.locator('.pr-actions-menu .overflow-menu-list')
  await expect(menu).toBeVisible()
  return menu
}

// Takes a screenshot of the page at 1600 and at 1280 px.
async function shootBothWidths(page: Page, name: string) {
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })
}

async function listRow(page: Page, query: string, title: string) {
  await page.goto(`/pull-requests${query}`)
  const row = page.getByTestId('pull-request-row').filter({ hasText: title })
  await expect(row).toBeVisible()
  return row
}

// The merge button stands in the row of the header actions, next to the vote control.
async function expectOneHeaderRow(page: Page) {
  const top = async (testId: string) => Math.round((await page.getByTestId(testId).boundingBox())!.y)
  const title = await top('pr-view-title')
  expect(Math.abs((await top('pr-merge-button')) - title)).toBeLessThan(16)
  expect(Math.abs((await top('pr-view-refresh')) - title)).toBeLessThan(16)
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|gitlab\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
  await recordMerges(page)
})

test('completes an Azure DevOps pull request with a squash commit and the linked work items after a queued completion', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  await openView(page, AZURE_DEVOPS_QUEUED)

  const button = page.getByTestId('pr-merge-button')
  await expect(button).toHaveText('Complete')
  await expect(button).toBeEnabled()
  await expectOneHeaderRow(page)
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-actions-header-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-actions-header-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })

  const dialog = await openDialog(page)
  await expect(dialog.getByTestId('pr-merge-title')).toHaveText('Complete pull request #1201')
  await expect(dialog.getByTestId('pr-merge-branches')).toHaveText('feature/delivery-date → main')
  await expect(dialog.getByTestId('pr-merge-head')).toHaveText('Merges the head commit 6e8a0c2')
  await expect(dialog.getByTestId('pr-merge-strategy').locator('option')).toHaveText(['Merge (no fast forward)', 'Squash commit', 'Semi-linear merge'])
  await expect(dialog.getByTestId('pr-merge-strategy')).toHaveValue('noFastForward')
  await expect(dialog.getByTestId('pr-merge-bypass')).toHaveCount(0)
  await expect(dialog.getByTestId('pr-merge-delete-branch')).not.toBeChecked()
  await dialog.getByTestId('pr-merge-strategy').selectOption({ label: 'Squash commit' })
  await dialog.getByTestId('pr-merge-work-items').check()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-complete-dialog.png` })

  await dialog.getByTestId('pr-merge-submit').click()
  await expect.poll(() => lastMerge(page)).toEqual({
    headSha: '6e8a0c2d4f5b40516273849a0b1c2d3e4f5061cc',
    strategy: 'squash',
    deleteSourceBranch: false,
    transitionWorkItems: true,
  })

  // Azure DevOps queues the completion. The readiness line shows it until a later read lists the pull request merged.
  await expect(dialog).toHaveCount(0)
  await expect(page.getByTestId('pr-readiness-completion')).toHaveText('Completion requested')
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-actions-completion-requested.png` })
  await expect(page.getByTestId('pr-view-state')).toHaveText('Merged', { timeout: 20_000 })
  await expect(page.getByTestId('pr-merge-button')).toHaveCount(0)
  await expect(page.getByTestId('pr-readiness-completion')).toHaveCount(0)
  expect(pageErrors).toEqual([])
})

test('completes a blocked Azure DevOps pull request with a bypass of the branch policies and a reason', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await makeAdministrator(page)
  await openView(page, AZURE_DEVOPS_BLOCKED)

  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Blocked')
  const dialog = await openDialog(page)
  await expect(dialog.getByTestId('pr-merge-blocker')).toHaveText(['Minimum number of reviewers (rejected)', 'Build propr-ci (running)'])
  await expect(dialog.getByTestId('pr-merge-action-message')).toContainText('You can complete the pull request with a bypass of the branch policies')

  // Without the bypass, Azure DevOps refuses the completion because of the branch policies, and the dialog stays open.
  await dialog.getByTestId('pr-merge-submit').click()
  const notice = dialog.getByTestId('pr-merge-notice')
  await expect(notice).toContainText('Azure DevOps refused the completion because of the branch policies')
  await expect(notice.getByTestId('pr-merge-notice-blocker')).toHaveText(['Minimum number of reviewers (rejected)', 'Build propr-ci (running)'])

  await dialog.getByTestId('pr-merge-bypass').check()
  await expect(dialog.getByTestId('pr-merge-bypass-note'))
    .toHaveText('Azure DevOps records the bypass and the reason in the pull request. ProPR records it in the audit history of the tenant.')
  await expect(dialog.getByTestId('pr-merge-submit')).toBeDisabled()
  await dialog.getByTestId('pr-merge-bypass-reason').fill('The outage fix cannot wait for the nightly build.')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-bypass-dialog.png` })

  await dialog.getByTestId('pr-merge-submit').click()
  await expect.poll(() => lastMerge(page)).toMatchObject({ bypassPolicies: true, bypassReason: 'The outage fix cannot wait for the nightly build.' })
  await expect(dialog).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Merged')
})

test('shows the note of a GitHub merge whose branch deletion failed', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, GITHUB_HANDBOOK)

  const dialog = await openDialog(page)
  await expect(dialog.getByTestId('pr-merge-title')).toHaveText('Merge pull request #9')
  await expect(dialog.getByTestId('pr-merge-strategy').locator('option')).toHaveText(['Create a merge commit', 'Squash and merge'])
  await expect(dialog.getByTestId('pr-merge-work-items')).toHaveCount(0)
  await dialog.getByTestId('pr-merge-delete-branch').check()
  await dialog.getByTestId('pr-merge-submit').click()

  await expect(dialog).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Merged')
  await expect(page.getByTestId('pr-merge-note'))
    .toHaveText('GitHub merged the pull request but did not delete the branch feature/delivery-date (HTTP 403).')
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-actions-github-note.png` })
})

test('merges a GitLab merge request with squashed commits after an approval', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, GITLAB)

  // The required approval is missing, so the button is disabled with the reason, and the blocker names it.
  const button = page.getByTestId('pr-merge-button')
  await expect(button).toBeDisabled()
  await expect(button).toHaveAttribute('title', 'GitLab does not merge the pull request now: 0 of 1 required approvals.')
  await page.getByTestId('pr-vote-main').click()
  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Ready to merge')
  await expect(button).toBeEnabled()

  const dialog = await openDialog(page)
  await expect(dialog.getByTestId('pr-merge-strategy')).toHaveCount(0)
  await expect(dialog.getByTestId('pr-merge-method')).toHaveText('Merge method of the project: Merge commit')
  await expect(dialog.getByTestId('pr-merge-delete-branch')).toBeChecked()
  await dialog.getByTestId('pr-merge-squash').check()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-gitlab-dialog.png` })

  await dialog.getByTestId('pr-merge-submit').click()
  await expect.poll(() => lastMerge(page)).toEqual({ headSha: '4d6f8b0c2e3a40516273849a0b1c2d3e4f5061bb', squash: true, deleteSourceBranch: true })
  await expect(page.getByTestId('pr-view-state')).toHaveText('Merged')
})

test('keeps the choices of the dialog after new commits and merges the loaded head', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, FORGEJO)

  const dialog = await openDialog(page)
  await dialog.getByTestId('pr-merge-strategy').selectOption({ label: 'Create squash commit' })
  await dialog.getByTestId('pr-merge-message').fill('Show the delivery date in the cart')
  const pushed = await push(page, FORGEJO)
  await dialog.getByTestId('pr-merge-submit').click()

  const notice = dialog.getByTestId('pr-merge-notice')
  await expect(notice).toContainText('The pull request has new commits. Load them and check the changes before you merge.')
  await expect(dialog.getByTestId('pr-merge-submit')).toBeDisabled()
  await expect(dialog.getByTestId('pr-merge-strategy')).toHaveValue('squash')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-new-commits.png` })

  await notice.getByTestId('pr-merge-load-new-commits').click()
  await expect(dialog).toHaveCount(0)
  await expect(page.getByTestId('pr-tab-changes')).toHaveAttribute('aria-selected', 'true')

  const reopened = await openDialog(page)
  await expect(reopened.getByTestId('pr-merge-head')).toHaveText(`Merges the head commit ${pushed.slice(0, 7)}`)
  await expect(reopened.getByTestId('pr-merge-strategy')).toHaveValue('squash')
  await expect(reopened.getByTestId('pr-merge-message')).toHaveValue('Show the delivery date in the cart')
  await expect(reopened.getByTestId('pr-merge-notice')).toHaveCount(0)
  await reopened.getByTestId('pr-merge-submit').click()
  await expect.poll(() => lastMerge(page)).toMatchObject({ headSha: pushed, strategy: 'squash', message: 'Show the delivery date in the cart' })
  await expect(page.getByTestId('pr-view-state')).toHaveText('Merged')
})

test('offers no merge button to a Client viewer or a user without a token for the host', async ({ page }) => {
  await login(page)
  await actAs(page, 'victor')
  await openView(page, FORGEJO)
  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Ready to merge')
  await expect(page.getByTestId('pr-merge-control')).toHaveCount(0)

  await actAs(page, 'alice')
  await openView(page, GITLAB_WITHOUT_TOKEN)
  await page.getByTestId('pr-account').click()
  await expect(page.getByTestId('comment-access-reason')).toContainText('add a source control account for acme/platform on gitlab.example.com')
  await expect(page.getByTestId('pr-merge-control')).toHaveCount(0)
})

test('closes a Forgejo pull request after the confirmation and reopens it from the More actions menu', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  await openView(page, FORGEJO)

  const menu = await openMenu(page)
  await expect(menu.getByTestId('pr-state-action')).toHaveText(['Close', 'Reopen', 'Mark as ready', 'Mark as draft'])
  await expect(menu.locator('[data-action="reopen"]')).toBeDisabled()
  await expect(menu.getByTestId('pr-state-action-message')).toHaveText([
    'This pull request is open.',
    'This pull request is not a draft.',
    'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.',
  ])
  await shootBothWidths(page, 'pr-actions-menu')
  // On a window of 320 px the notes wrap within the window, and the menu stays inside it.
  await page.setViewportSize({ width: 320, height: 800 })
  const box = (await menu.boundingBox())!
  expect(box.x).toBeGreaterThanOrEqual(0)
  expect(box.x + box.width).toBeLessThanOrEqual(320)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-menu-320.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })

  // The confirmation is a modal dialog named by its question. It takes the focus on Cancel, Escape cancels it, and the
  // focus returns to the button of the menu.
  await menu.locator('[data-action="close"]').click()
  const confirmation = page.getByRole('alertdialog', { name: 'Close pull request #39? Forgejo closes it without merging. You can reopen it later.' })
  await expect(confirmation).toBeVisible()
  await expect(confirmation.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(confirmation).toHaveCount(0)
  await expect(page.locator('.pr-actions-menu .overflow-menu-trigger')).toBeFocused()
  await expect(page.getByTestId('pr-view-state')).toHaveText('Open')

  await (await openMenu(page)).locator('[data-action="close"]').click()
  await expect(confirmation).toBeVisible()
  // Cancel stands first and the confirmation last, as in the other dialogs, and both buttons have the same shape and height.
  const cancel = (await confirmation.getByRole('button', { name: 'Cancel' }).boundingBox())!
  const confirm = (await confirmation.getByRole('button', { name: 'Close' }).boundingBox())!
  expect(cancel.x).toBeLessThan(confirm.x)
  expect(cancel.height).toBe(confirm.height)
  const radius = (name: string) => confirmation.getByRole('button', { name }).evaluate((button) => getComputedStyle(button).borderRadius)
  expect(await radius('Cancel')).toBe(await radius('Close'))
  await shootBothWidths(page, 'pr-actions-confirm-close')
  await confirmation.getByRole('button', { name: 'Close' }).click()

  await expect(page.getByTestId('pr-view-state')).toHaveText('Closed')
  await expect(page.getByTestId('pr-merge-button')).toBeDisabled()
  await expect(page.getByTestId('pr-merge-button')).toHaveAttribute('title', 'This pull request is closed. Reopen it before you merge it.')
  await expect((await listRow(page, '?state=closed', 'retry payment webhooks')).locator('.state-badge')).toHaveText('Closed')

  await openView(page, FORGEJO)
  await (await openMenu(page)).locator('[data-action="reopen"]').click()
  await expect(confirmation).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Open')
  await expect(page.getByTestId('pr-merge-button')).toBeEnabled()
  expect(pageErrors).toEqual([])
})

test('publishes a Forgejo draft without the WIP: prefix and converts it back to a draft', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, FORGEJO_DRAFT)
  await expect(page.getByTestId('pr-view-title')).toHaveText('WIP: Move invoice numbering into the ledger service')
  await expect(page.getByTestId('pr-view-state')).toHaveText('Draft')
  // The badge shows the draft, so the row lists no draft blocker beside it.
  await expect(page.getByTestId('pr-merge-button')).toHaveAttribute('title', 'This pull request is a draft. Publish it before you merge it.')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['No status check has reported yet (not reported)'])
  await shootBothWidths(page, 'pr-actions-draft-readiness')

  const menu = await openMenu(page)
  await expect(menu.locator('[data-action="ready"]')).toHaveText('Mark as ready')
  await menu.locator('[data-action="ready"]').click()
  await expect(page.locator('.confirm-dialog')).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Open')
  await expect(page.getByTestId('pr-view-title')).toHaveText('Move invoice numbering into the ledger service')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['No status check has reported yet (not reported)'])
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-actions-published.png` })
  const published = await listRow(page, '', 'Move invoice numbering')
  await expect(published.getByTestId('pull-request-title')).toHaveText('Move invoice numbering into the ledger service')
  await expect(published.locator('.state-badge')).toHaveText('Open')
  await shootBothWidths(page, 'pr-actions-published-list')

  await openView(page, FORGEJO_DRAFT)
  await (await openMenu(page)).locator('[data-action="draft"]').click()
  await expect(page.locator('.confirm-dialog')).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Draft')
  await expect(page.getByTestId('pr-view-title')).toHaveText('WIP: Move invoice numbering into the ledger service')
  await expect(page.getByTestId('pr-merge-button')).toHaveAttribute('title', 'This pull request is a draft. Publish it before you merge it.')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['No status check has reported yet (not reported)'])
  const drafted = await listRow(page, '', 'Move invoice numbering')
  await expect(drafted.getByTestId('pull-request-title')).toHaveText('WIP: Move invoice numbering into the ledger service')
  await expect(drafted.locator('.state-badge')).toHaveText('Draft')
  await shootBothWidths(page, 'pr-actions-drafted-list')
})

test('asks before an Azure DevOps conversion to a draft and before an abandonment', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, AZURE_DEVOPS_QUEUED)

  const menu = await openMenu(page)
  await expect(menu.getByTestId('pr-state-action')).toHaveText(['Abandon', 'Reactivate', 'Publish', 'Mark as draft'])
  await expect(menu.getByTestId('pr-state-action-message').last()).toHaveText('Azure DevOps removes all votes of the pull request when it becomes a draft.')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-actions-menu-azure-devops.png` })
  await menu.locator('[data-action="draft"]').click()
  const confirmation = page.locator('.confirm-dialog')
  await expect(confirmation.locator('p')).toHaveText('Mark pull request #1201 as a draft? Azure DevOps removes all votes of the pull request.')
  await shootBothWidths(page, 'pr-actions-confirm-draft')
  await confirmation.getByRole('button', { name: 'Mark as draft' }).click()

  await expect(page.getByTestId('pr-view-state')).toHaveText('Draft')
  await expect(page.getByTestId('pr-vote-main')).toHaveAttribute('title', 'Azure DevOps disables voting while the pull request is a draft.')

  await (await openMenu(page)).locator('[data-action="close"]').click()
  await expect(confirmation.locator('p')).toHaveText('Abandon pull request #1201? You can reactivate it later.')
  await shootBothWidths(page, 'pr-actions-confirm-abandon')
  await confirmation.getByRole('button', { name: 'Cancel' }).click()
  await expect(confirmation).toHaveCount(0)
  await expect(page.getByTestId('pr-view-state')).toHaveText('Draft')
})
