// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const STOREFRONT = { provider: 'github', host: 'https://github.com', repository: 'acme/storefront', number: '7' }
const STOREFRONT_HEAD = '7a1c4e9b2d3f40516273849a0b1c2d3e4f506172'
const STOREFRONT_FIRST = '9e3779b12d3f40516273849a0b1c2d3e4f506172'
const SHOP = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }
const PLATFORM_SHOP = { provider: 'gitLab', host: 'https://gitlab.example.com', repository: '301', number: '12' }
const WEB = { provider: 'gitLab', host: 'https://gitlab.com', repository: '402', number: '5' }
const BACKEND = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'backend-service', number: '42' }

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

async function openCommits(page: Page, identity: Record<string, string>, extra: Record<string, string> = {}) {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...identity, clientId: '1', tab: 'commits', ...extra }))
  await expect(page.getByTestId('pr-view-title')).toBeVisible()
  return page.getByTestId('pr-panel-commits')
}

async function expectNoHorizontalPageScroll(page: Page) {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  expect(overflow).toBeLessThanOrEqual(0)
}

// The subject, the merge mark, the short hash and the link of a row stand side by side without overlapping, and the row
// stays inside the list.
async function expectRowsWithoutOverlap(list: Locator) {
  const listBox = (await list.boundingBox())!
  for (const row of await list.getByTestId('commit-row').all()) {
    const parts = [row.getByTestId('commit-open'), row.getByTestId('commit-merge'), row.getByTestId('commit-row-sha'), row.getByTestId('commit-row-provider-link')]
    const boxes = []
    for (const part of parts) {
      if (await part.count() > 0) boxes.push((await part.boundingBox())!)
    }
    for (let index = 1; index < boxes.length; index++) {
      expect(boxes[index]!.x).toBeGreaterThanOrEqual(boxes[index - 1]!.x + boxes[index - 1]!.width - 0.5)
    }
    const last = boxes[boxes.length - 1]!
    expect(last.x + last.width).toBeLessThanOrEqual(listBox.x + listBox.width + 0.5)
  }
}

async function screenshots(page: Page, check: () => Promise<void>, name: string) {
  for (const [width, height] of [[1600, 1000], [1280, 900]] as const) {
    await page.setViewportSize({ width, height })
    // The pointer leaves the page, so no row shows its hover state.
    await page.mouse.move(0, 0)
    await expectNoHorizontalPageScroll(page)
    await check()
    await page.screenshot({ path: `${SCREENSHOTS}/${name}-${width}.png` })
  }
  await page.setViewportSize({ width: 1600, height: 1000 })
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The requests to the mock providers are answered here, so the test sends no request to the example hosts.
  await page.context().route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|gitlab\.com|github\.com|dev\.azure\.com)\//, (route) =>
    route.fulfill({ status: 404, body: '' }))
})

test('lists the commits of a GitHub pull request and shows the diff of a selected commit, which the address keeps', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  const panel = await openCommits(page, STOREFRONT)

  // The tab follows Changes and shows the number of commits.
  await expect(page.getByRole('tab')).toHaveText(['Conversation', 'Changes', 'Commits4', 'Reviews', 'Code Quality'])
  await expect(page.getByTestId('pr-tab-commits')).toHaveAttribute('aria-selected', 'true')

  // GitHub lists the commits oldest first; the merge commit is marked and every commit links to GitHub.
  const list = panel.getByTestId('commits-list')
  const rows = list.getByTestId('commit-row')
  await expect(rows.getByTestId('commit-open')).toHaveText([
    'Add discount codes', 'Apply the discount to the cart total', 'Rename prices.ts to pricing.ts and remove the legacy coupons',
    "Merge branch 'main' into feature/delivery-date",
  ])
  await expect(rows.nth(3).getByTestId('commit-merge')).toBeVisible()
  await expect(rows.nth(0).getByTestId('commit-merge')).toHaveCount(0)
  await expect(rows.nth(3).getByTestId('commit-row-sha')).toHaveText(STOREFRONT_HEAD.slice(0, 7))
  await expect(rows.nth(0).getByTestId('commit-row-provider-link')).toHaveAttribute('href', `https://github.com/acme/storefront/commit/${STOREFRONT_FIRST}`)
  await rows.nth(0).getByTestId('commit-row-message').locator('summary').click()
  await expect(rows.nth(0).locator('.commit-row-body')).toHaveText('Each code has a percentage and an optional expiry date.\nCodes are compared without regard to case.')
  await screenshots(page, () => expectRowsWithoutOverlap(list), 'commits-list')

  // A commit opens its files and diffs against its first parent in the file browser, and the address keeps the commit.
  await rows.nth(0).getByTestId('commit-open').click()
  await expect(page).toHaveURL(new RegExp(`commit=${STOREFRONT_FIRST}`))
  await expect(panel.getByTestId('commit-subject')).toHaveText('Add discount codes')
  await expect(panel.getByTestId('commit-parent')).toContainText('compared with its parent')
  await expect(panel.getByTestId('browser-file-count')).toHaveText('2 / 2')
  const discounts = panel.locator('[data-testid="browser-diff-section"][data-diff-file-path="src/discounts.ts"]')
  await expect(discounts.locator('.d2h-code-line-ctn', { hasText: 'export interface DiscountCode {' }).first()).toBeVisible()
  await expect(discounts.getByTestId('diff-file-provider-link')).toHaveAttribute('href', `https://github.com/acme/storefront/blob/${STOREFRONT_FIRST}/src/discounts.ts`)
  // The diff of a commit takes no comments on lines, so a line under the pointer shows no comment button.
  await discounts.locator('.d2h-code-line-ctn', { hasText: 'export interface DiscountCode {' }).first().hover()
  await expect(panel.getByTestId('diff-line-comment')).toHaveCount(0)
  await screenshots(page, async () => {
    const header = (await panel.getByTestId('commit-header').boundingBox())!
    const browser = (await panel.getByTestId('retained-archive-section').boundingBox())!
    expect(browser.y).toBeGreaterThanOrEqual(header.y + header.height)
    expect(header.x + header.width).toBeLessThanOrEqual((await panel.boundingBox())!.x + (await panel.boundingBox())!.width + 0.5)
  }, 'commits-selected-commit')

  // A reload opens the same commit, and the other tabs keep it for the return.
  await page.reload()
  await expect(panel.getByTestId('commit-subject')).toHaveText('Add discount codes')
  await page.getByTestId('pr-tab-changes').click()
  await page.getByTestId('pr-tab-commits').click()
  await expect(panel.getByTestId('commit-subject')).toHaveText('Add discount codes')

  await panel.getByTestId('commit-back').click()
  await expect(page).not.toHaveURL(/commit=/)
  await expect(rows).toHaveCount(4)
  expect(pageErrors).toEqual([])
})

test('compares a Forgejo merge commit with its first parent and links a GitLab commit to GitLab', async ({ page }) => {
  await login(page)
  const shop = await openCommits(page, SHOP)
  const merge = shop.getByTestId('commit-row').first()
  await expect(merge.getByTestId('commit-merge')).toBeVisible()
  await merge.getByTestId('commit-open').click()
  await expect(shop.getByTestId('browser-file-count')).toHaveText('1 / 1')
  await expect(shop.locator('[data-testid="browser-diff-section"][data-diff-file-path="README.md"]')).toBeVisible()

  const platform = await openCommits(page, PLATFORM_SHOP)
  const first = platform.getByTestId('commit-row').first()
  await expect(first.getByTestId('commit-row-provider-link')).toHaveAttribute('href', /^https:\/\/gitlab\.example\.com\/acme\/platform\/shop\/-\/commit\/[0-9a-f]{40}$/)
  // GitLab lists no parents with the commits, so the list marks no merge commit.
  await expect(platform.getByTestId('commit-merge')).toHaveCount(0)
})

test('states the limit of the list and the failed read of the commits', async ({ page }) => {
  await login(page)
  const backend = await openCommits(page, BACKEND)
  await expect(page.getByTestId('pr-tab-count')).toHaveText('250+')
  await expect(backend.getByTestId('commits-truncated')).toContainText('ProPR lists at most 250 commits of a pull request.')
  await expect(backend.getByTestId('commit-row')).toHaveCount(250)

  const web = await openCommits(page, WEB)
  await expect(web.getByTestId('commits-live-failure-text')).toHaveText(
    'ProPR could not read the commits from the provider. The provider limited the rate of requests. ProPR reads the pull request again on the '
    + 'next refresh. The data that ProPR retained for this client holds no commits.',
  )
  await expect(page.getByTestId('pr-tab-count')).toHaveCount(0)

  // A commit outside the commit list opens the notice and no diff.
  await openCommits(page, STOREFRONT, { commit: 'd'.repeat(40) })
  await expect(page.getByTestId('commit-unknown')).toContainText('The commits of the pull request do not include ddddddd.')
})
