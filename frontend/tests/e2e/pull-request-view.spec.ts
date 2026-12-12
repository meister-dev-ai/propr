// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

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

async function middle(locator: Locator) {
  const box = (await locator.boundingBox())!
  return box.y + box.height / 2
}

// The number of characters that the heading shows: all of them when the title fits, and otherwise the longest prefix
// whose laid-out width together with the ellipsis fits into the width of the heading. The width of the prefix comes from
// the text of the heading, and the width of the ellipsis from a canvas in the font of the heading.
async function shownTitleCharacters(heading: Locator) {
  return heading.evaluate((element) => {
    const text = element.firstChild as Text
    const content = text.textContent ?? ''
    if (element.scrollWidth <= element.clientWidth) return content.length
    const context = document.createElement('canvas').getContext('2d')!
    context.font = getComputedStyle(element).font
    const ellipsis = context.measureText('…').width
    const left = element.getBoundingClientRect().left
    const range = document.createRange()
    let shown = 0
    for (let end = 1; end <= content.length; end++) {
      range.setStart(text, 0)
      range.setEnd(text, end)
      if (range.getBoundingClientRect().right - left + ellipsis > element.clientWidth) break
      shown = end
    }
    return shown
  })
}

// The title shows at least 40 characters or all of them, and holds the full title in its title attribute.
async function expectReadableTitle(page: Page, title: string) {
  const heading = page.getByTestId('pr-view-title')
  await expect(heading).toHaveAttribute('title', title)
  expect(await shownTitleCharacters(heading)).toBeGreaterThanOrEqual(Math.min(40, title.length))
}

// The vertical middles of the given parts of the header row, each with a name for the message of a failed check.
async function middlesOf(page: Page, selector: string) {
  return page.locator('.header-row').evaluate((row, parts) =>
    Array.from(row.querySelectorAll<HTMLElement>(parts))
      .map((element) => ({ element, box: element.getBoundingClientRect() }))
      .filter(({ box }) => box.width > 0)
      .map(({ element, box }) => ({ name: `${element.className || element.tagName} ${element.textContent?.trim() ?? ''}`.trim(), middle: box.top + box.height / 2 })),
  selector)
}

// The tabs and the controls of the header lie inside the window, and the tabs show all their buttons.
async function expectHeaderInsideTheWindow(page: Page) {
  const width = page.viewportSize()!.width
  const rights = await page.locator('.header-row').evaluate((row) =>
    Array.from(row.querySelectorAll('.pr-tabs [role="tab"], .header-actions > *')).map((element) => element.getBoundingClientRect().right))
  for (const right of rights) expect(right).toBeLessThanOrEqual(width)
  expect(await page.locator('.pr-tabs').evaluate((element) => element.scrollWidth <= element.clientWidth)).toBe(true)
}

// The back link, the title, the state and every control share the first row, and the tabs form one row below them.
async function expectTabsBelowTheTitle(page: Page, title: string) {
  const line = await middle(page.getByTestId('pr-view-title'))
  for (const part of await middlesOf(page, '[data-testid="pr-back-link"], [data-testid="pr-view-state"], .header-actions > *')) {
    expect(Math.abs(part.middle - line), part.name).toBeLessThan(4)
  }
  await expectReadableTitle(page, title)
  const titleBottom = await page.locator('.pr-title-row').evaluate((element) => element.getBoundingClientRect().bottom)
  const tops = await page.locator('.pr-tabs [role="tab"]').evaluateAll((elements) =>
    elements.map((element) => Math.round(element.getBoundingClientRect().top)))
  expect(new Set(tops).size).toBe(1)
  expect(tops[0]).toBeGreaterThan(titleBottom)
  await expectHeaderInsideTheWindow(page)
}

// The back link, the title, every tab and every control share one row.
async function expectHeaderInOneRow(page: Page, title: string) {
  const line = await middle(page.getByTestId('pr-view-title'))
  for (const part of await middlesOf(page, '[data-testid="pr-back-link"], .pr-tabs [role="tab"], .header-actions > *')) {
    expect(Math.abs(part.middle - line), part.name).toBeLessThan(4)
  }
  await expectReadableTitle(page, title)
  await expectHeaderInsideTheWindow(page)
}

async function openCartFromList(page: Page) {
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  const cart = page.getByTestId('pull-request-row').filter({ hasText: 'Validate the cart total' })
  await cart.getByTestId('pull-request-view').click()
  await page.waitForURL(/\/pull-requests\/view\?/)
  await expect(page.getByTestId('pr-view-title')).toHaveText('Validate the cart total before the checkout starts')
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the pull request list.')
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('opens a pull request from the Pull Requests tab and returns to the list with its filters', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')

  // The filters stand in the address of the list.
  await page.getByTestId('pull-requests-state-merged').click()
  await expect(page).toHaveURL(/\/pull-requests\?state=open(%2C|,)draft(%2C|,)merged$/)
  const cart = page.getByTestId('pull-request-row').filter({ hasText: 'Validate the cart total' })
  await cart.getByTestId('pull-request-view').click()
  await page.waitForURL(/\/pull-requests\/view\?/)

  const url = new URL(page.url())
  expect(Object.fromEntries(url.searchParams)).toEqual({
    provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: '1', from: 'pull-requests',
  })
  await expect(page.getByTestId('pr-view-title')).toHaveText('Validate the cart total before the checkout starts')
  await expect(page.getByTestId('pr-view-state')).toHaveText('Open')
  await expect(page.getByTestId('pr-view-branches')).toHaveText('feature/cart-validation → main')
  await expect(page.getByTestId('pr-view-votes')).toHaveText('Changes requested')
  await expect(page.getByTestId('pr-view-provider-link')).toHaveAttribute('href', 'https://git.example.com/acme/shop/pulls/42')
  await expect(page.getByTestId('pr-client-select').locator('option')).toHaveText(['Acme Corp', 'Umbrella Corp'])
  await expect(page.getByTestId('pr-back-link')).toHaveText('← Back to pull requests')
  await expect(page.getByTestId('nav-pull-requests')).toHaveClass(/router-link-active/)
  await expect(page.getByTestId('pr-tab-conversation')).toHaveClass(/tab-active/)

  // The title of pull request #42 and the client select leave too little width for the tabs beside a readable title.
  await expect(async () => expectTabsBelowTheTitle(page, 'Validate the cart total before the checkout starts')).toPass()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-from-pull-requests-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await expect(async () => expectTabsBelowTheTitle(page, 'Validate the cart total before the checkout starts')).toPass()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-from-pull-requests-1280.png` })
  // On a narrow window the header wraps, and the More actions button stays inside the window.
  await page.setViewportSize({ width: 600, height: 900 })
  const more = page.locator('.pr-actions-menu .overflow-menu-trigger')
  await expect(more).toBeInViewport({ ratio: 1 })
  const narrow = (await more.boundingBox())!
  expect(narrow.x + narrow.width).toBeLessThanOrEqual(600)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-from-pull-requests-600.png` })
  // Between the widths of the two layouts the title of #42 stands beside the tabs and ends with an ellipsis. At every
  // width the title shows at least 40 characters while the tabs stand beside it.
  let shortenedBesideTheTabs = 0
  for (let width = 1680; width <= 1880; width += 8) {
    await page.setViewportSize({ width, height: 1000 })
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    const titleBottom = await page.locator('.pr-title-row').evaluate((element) => element.getBoundingClientRect().bottom)
    const tabsTop = await page.getByTestId('pr-tab-conversation').evaluate((element) => element.getBoundingClientRect().top)
    if (tabsTop > titleBottom) continue
    const heading = page.getByTestId('pr-view-title')
    expect(await shownTitleCharacters(heading), `title beside the tabs at ${width} px`).toBeGreaterThanOrEqual(40)
    if (await heading.evaluate((element) => element.scrollWidth > element.clientWidth)) shortenedBesideTheTabs++
  }
  expect(shortenedBesideTheTabs).toBeGreaterThan(0)
  await page.setViewportSize({ width: 1600, height: 1000 })

  await page.getByTestId('pr-back-link').click()
  await expect(page).toHaveURL(/\/pull-requests\?state=open(%2C|,)draft(%2C|,)merged$/)
  await expect(page.getByTestId('pull-requests-state-merged')).toHaveAttribute('aria-pressed', 'true')
  await expect(page.getByTestId('pull-request-row')).toHaveCount(5)
  expect(pageErrors).toEqual([])
})

test('keeps the back link, a short title, the tabs and the controls in one row on a wide window', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.goto('/pull-requests/view?' + new URLSearchParams({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '44', clientId: '1' }))
  await expect(page.getByTestId('pr-view-title')).toHaveText('Show the shipping costs in the cart')
  await expect(page.getByTestId('pr-readiness-line')).toBeVisible()
  await expect(async () => expectHeaderInOneRow(page, 'Show the shipping costs in the cart')).toPass()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-short-title-1600.png` })
  expect(pageErrors).toEqual([])
})

test('replaces an old link by the address of the pull request and returns to the review history', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)

  const query = new URLSearchParams({ clientId: '1', providerScopePath: 'https://dev.azure.com/acme', providerProjectKey: 'proj-x', repositoryId: 'backend-service', pullRequestId: '42' })
  await page.goto('/pr-review?' + query)
  await page.waitForURL(/\/pull-requests\/view\?provider=/)

  const url = new URL(page.url())
  expect(Object.fromEntries(url.searchParams)).toEqual({
    provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'backend-service', number: '42', clientId: '1',
  })
  await expect(page.getByTestId('pr-view-title')).toHaveText('feat: Add authentication middleware')
  await expect(page.getByTestId('pr-view-state')).toHaveCount(0)
  await expect(page.getByTestId('pr-view-meta')).toContainText('The title and the branches come from the newest review job.')
  await expect(page.getByTestId('pr-client-select')).toHaveCount(0)
  await expect(page.getByTestId('pr-back-link')).toHaveText('← Back to reviews')
  await expect(page.getByTestId('nav-pull-requests')).not.toHaveClass(/router-link-active/)
  await expect(page.locator('.nav-link.router-link-active')).toHaveText(/Reviews/)

  // No pull request list of the client covers the repository, so the conversation comes from the retained threads.
  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.getByTestId('conversation-source-notice')).toContainText('The threads below come from the data that ProPR retained for this client.')
  await expect(conversation.getByText('Can we double-check the token refresh path before merging?')).toBeVisible()

  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-old-link-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-old-link-1280.png` })

  await page.getByTestId('pr-back-link').click()
  await page.waitForURL('**/reviews')
  expect(pageErrors).toEqual([])
})

test('lists the reviews of every client in the Reviews tab and keeps the tab and the client in the address', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openCartFromList(page)

  await page.getByTestId('pr-tab-reviews').click()
  await expect(page).toHaveURL(/[?&]tab=reviews(&|$)/)
  const tab = page.getByTestId('pr-reviews-tab')
  await expect(tab.getByTestId('pr-reviews-total')).toHaveText('24')
  await expect(tab.getByTestId('pr-review-job')).toHaveCount(20)
  await expect(tab.getByTestId('pr-review-job-client').nth(0)).toHaveText('Acme Corp')
  await expect(tab.getByTestId('pr-review-job-client').nth(1)).toHaveText('Umbrella Corp')
  await expect(tab).toContainText('The memory records belong to Acme Corp.')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-reviews-tab-1600.png` })

  await tab.getByTestId('pr-reviews-pager').getByRole('button', { name: 'Older →' }).click()
  await expect(tab.getByTestId('pr-reviews-pager')).toContainText('Page 2 of 2')
  await expect(tab.getByTestId('pr-review-job')).toHaveCount(4)

  await page.getByTestId('pr-client-select').selectOption('3')
  await expect(page).toHaveURL(/[?&]clientId=3(&|$)/)
  await expect(page).toHaveURL(/[?&]tab=reviews(&|$)/)
  await expect(tab).toContainText('The memory records belong to Umbrella Corp.')

  // A reload opens the same tab in the same client.
  await page.reload()
  await expect(page.getByTestId('pr-tab-reviews')).toHaveClass(/tab-active/)
  await expect(page.getByTestId('pr-client-select')).toHaveValue('3')
  expect(pageErrors).toEqual([])
})

// A review that the header starts and stops before its first file recorded no protocol. While it is queued, its row
// links the job page, which shows the protocol rows as soon as the review records them. Once it is stopped, the row
// says that no protocol exists.
// A review stopped before its first file has no protocol. Its row links the job page as Details, and the job page gives
// the same reason for the missing protocol.
test('links the job page as Details in the Reviews tab for a review that ended before its first file', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  await page.getByTestId('pull-request-row').filter({ hasText: 'Move invoice numbering' }).getByTestId('pull-request-view').click()
  await page.waitForURL(/\/pull-requests\/view\?/)

  await page.getByTestId('pull-request-start').click()
  await expect(page.locator('.action-message')).toHaveText('Review queued.')
  await page.getByTestId('pr-tab-reviews').click()
  const tab = page.getByTestId('pr-reviews-tab')
  const row = tab.getByTestId('pr-review-job')
  await expect(row).toHaveCount(1)
  await expect(row).toContainText('Pending')
  await expect(row.getByRole('link', { name: 'Protocol ↗' })).toBeVisible()

  await page.getByTestId('pull-request-stop').click()
  await expect(page.locator('.action-message')).toHaveText('Review stopped. ProPR starts no automatic review of this pull request until the next push.')
  await expect(row).toContainText('Stopped')
  await expect(row.getByTestId('pr-review-job-no-protocol')).toHaveText('No protocol')
  await expect(row.getByTestId('pr-review-job-no-protocol'))
    .toHaveAttribute('title', 'ProPR recorded no protocol for this review, because the review ended before it reached its first file.')
  await expect(row.getByRole('link', { name: 'Protocol ↗' })).toHaveCount(0)
  await expect(row.getByTestId('pr-review-job-details')).toHaveText('Details ↗')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-reviews-tab-no-protocol-1600.png` })

  await row.getByTestId('pr-review-job-details').click()
  await page.waitForURL(/\/jobs\/job-hub-started-\d+\/protocol/)
  await expect(page.getByTestId('protocol-none'))
    .toHaveText('ProPR recorded no protocol for this review, because the review ended before it reached its first file.')
  expect(pageErrors).toEqual([])
})

// The newer review of acme/shop #42 in Acme Corp has completed while an older review still runs. The row of the list and
// the header of the PR view offer Stop, and the stop ends the older review.
test('offers Stop in the list and in the header while an older review runs after the newer one has completed', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await mockRequest(page, '/api/__mock/pull-requests/overlapping-review?enabled=true')
  await page.goto('/pull-requests')

  const cart = page.getByTestId('pull-request-row').filter({ hasText: 'Validate the cart total' })
  await expect(cart.getByTestId('pull-request-review')).toHaveText('Reviewed')
  await expect(cart.getByTestId('pull-request-stop'))
    .toHaveAttribute('aria-label', 'Stop the review. ProPR starts no automatic review of this pull request until the next push.')
  await page.screenshot({ path: `${SCREENSHOTS}/pull-requests-older-review-stop-1600.png` })

  await cart.getByTestId('pull-request-view').click()
  await page.waitForURL(/\/pull-requests\/view\?/)
  await expect(page.getByTestId('pull-request-stop')).toBeVisible()
  await page.getByTestId('pr-tab-reviews').click()
  const tab = page.getByTestId('pr-reviews-tab')
  await expect(tab.getByTestId('pr-reviews-total')).toHaveText('25')
  const older = tab.getByTestId('pr-review-job').filter({ hasText: 'Processing' })
  await expect(older).toHaveCount(1)
  await expect(older.getByRole('link', { name: 'Protocol ↗' })).toBeVisible()
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-older-review-stop-1600.png` })

  await page.getByTestId('pull-request-stop').click()
  await expect(page.locator('.action-message')).toHaveText('Review stopped. ProPR starts no automatic review of this pull request until the next push.')
  await expect(page.getByTestId('pull-request-stop')).toHaveCount(0)
  await expect(tab.getByTestId('pr-review-job').filter({ hasText: 'Processing' })).toHaveCount(0)
  await expect(tab.getByTestId('pr-review-job').filter({ hasText: 'Stopped' })).toHaveCount(1)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-header-older-review-stopped-1600.png` })
  expect(pageErrors).toEqual([])
})

test('shows the conversation of a pull request with its description, badges, images and filters', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  // The images of the mock provider are answered here, so the test sends no request to the example host.
  await page.route('https://git.example.com/**', (route) => route.fulfill({ status: 404, body: '' }))
  await login(page)
  await openCartFromList(page)

  const conversation = page.getByTestId('pr-panel-conversation')
  const threads = conversation.getByTestId('conversation-stream').getByTestId('retained-thread')
  await expect(threads).toHaveCount(8)
  await expect(conversation.getByTestId('conversation-source-notice')).toHaveCount(0)
  const description = conversation.getByTestId('conversation-description')
  await expect(description).toContainText('Requested in #3.')
  await expect(description.getByTestId('conversation-linked-item')).toContainText('Support discount codes at checkout')

  // Code Insights recorded a finding for the comment of ProPR, so its badges replace the badge line of the comment,
  // and no image is requested from shields.io.
  const cart = threads.filter({ hasText: 'An unknown code removes a discount' })
  await expect(cart.getByTestId('retained-finding-badges')).toContainText('Classification: Warning')
  await expect(cart.getByTestId('propr-badges')).toHaveCount(0)
  await expect(conversation.locator('img[src*="img.shields.io"]')).toHaveCount(0)

  // An uploaded image under an address without a host loads from the provider and sends no referrer.
  const image = conversation.locator('img[alt="Checkout total"]')
  await expect(image).toHaveAttribute('src', 'https://git.example.com/attachments/0f3c9a1e-77b2-4c55-9d1e-6a2b1c3d4e5f')
  await expect(image).toHaveAttribute('referrerpolicy', 'no-referrer')

  await expect(conversation.getByTestId('conversation-classification-counts')).toHaveText(/1\s*error\s*1\s*warning/)
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-conversation-1600.png` })

  const selection = conversation.getByTestId('conversation-selection')
  await selection.selectOption('open')
  await expect(threads).toHaveCount(2)
  await expect(description).toHaveCount(0)
  await selection.selectOption('resolved')
  await expect(threads).toHaveCount(1)
  await selection.selectOption('all')

  const author = conversation.getByTestId('conversation-author')
  await author.selectOption({ label: 'ProPR' })
  await expect(threads).toHaveCount(3)
  await author.selectOption({ label: 'Bob Example' })
  await expect(threads).toHaveCount(5)
  await author.selectOption({ label: 'Any author' })

  await conversation.getByTestId('conversation-search').fill('negative percentage')
  await expect(threads).toHaveCount(1)
  await conversation.getByTestId('conversation-search').fill('')

  await conversation.getByLabel('Filter finding severity').selectOption('error')
  await expect(threads).toHaveCount(1)
  await expect(threads.first()).toContainText('A code with a negative percentage raises the total.')
  await conversation.getByTestId('conversation-clear-filters').click()
  await expect(threads).toHaveCount(8)

  const side = conversation.getByTestId('conversation-side')
  await side.getByTestId('conversation-place-general').click()
  await expect(threads).toHaveCount(5)
  await side.locator('[data-file-path="src/discounts.ts"]').click()
  await expect(threads).toHaveCount(2)
  await side.getByTestId('conversation-path-search').fill('cart')
  await expect(side.locator('[data-file-path]')).toHaveCount(1)
  expect(pageErrors).toEqual([])
})

test('shows the badge line without a finding record, groups the activity of an Azure DevOps pull request and refuses a second refresh within ten seconds', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  await page.getByTestId('pull-request-row').filter({ hasText: 'Show the pull requests of all clients in one list' }).getByTestId('pull-request-view').click()
  await page.waitForURL(/\/pull-requests\/view\?/)

  const conversation = page.getByTestId('pr-panel-conversation')
  // Code Insights recorded no finding for the comment of ProPR, so its badge line shows as chips.
  const cart = conversation.getByTestId('retained-thread').filter({ hasText: 'An unknown code removes a discount' })
  await expect(cart.getByTestId('propr-badge')).toHaveText(['Severity: Warning', 'Risk: Medium', 'Impact: Moderate'])
  await expect(cart.getByTestId('retained-finding-badges')).toHaveCount(0)
  await expect(conversation.locator('img[src*="img.shields.io"]')).toHaveCount(0)
  const group = conversation.getByTestId('conversation-activity-group')
  await expect(group.locator('summary')).toHaveText('Activity (2)')
  await expect(group.getByTestId('conversation-activity-entry').first()).toBeHidden()
  await group.locator('summary').click()
  await expect(group.getByTestId('conversation-activity-entry')).toHaveText([/Carol Example is waiting for the author/, /Bob Example approved/])

  await conversation.getByTestId('conversation-selection').selectOption('activity')
  await expect(conversation.getByTestId('conversation-activity').getByTestId('conversation-activity-entry')).toHaveCount(2)
  await expect(conversation.getByTestId('conversation-stream').getByTestId('retained-thread')).toHaveCount(0)

  const refresh = page.getByTestId('pr-view-refresh')
  const first = page.waitForResponse((response) => response.url().includes('/pull-requests/view/refresh'))
  await refresh.click()
  expect((await first).status()).toBe(200)
  await expect(refresh).toBeEnabled()
  const second = page.waitForResponse((response) => response.url().includes('/pull-requests/view/refresh'))
  await refresh.click()
  expect((await second).status()).toBe(429)
  await expect(page.getByTestId('pr-view-refresh-message')).toHaveText(/^ProPR refreshed this pull request a moment ago\. Refresh again in \d+ seconds?\.$/)
  await expect(refresh).toBeDisabled()
  expect(pageErrors).toEqual([])
})

test('opens the file and line of a retained thread in the Changes tab', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  const query = new URLSearchParams({ clientId: '1', providerScopePath: 'https://dev.azure.com/acme', providerProjectKey: 'proj-x', repositoryId: 'backend-service', pullRequestId: '42' })
  await page.goto('/pr-review?' + query)
  await page.waitForURL(/\/pull-requests\/view\?provider=/)

  const notice = page.getByTestId('pr-panel-conversation').getByTestId('conversation-source-notice')
  await expect(notice).toContainText('No crawl configuration, webhook configuration or enabled scope of this client covers the repository.')
  await expect(notice).toContainText('The last activity in them is from')
  const location = page.getByTestId('pr-panel-conversation').getByTestId('thread-location')
  await expect(location).toHaveText('src/auth/middleware.ts:42')
  await location.click()

  await expect(page).toHaveURL(/[?&]tab=changes(&|$)/)
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('browser-scope-path')).toHaveText('src/auth/middleware.ts')
  await expect(changes.getByTestId('browser-diff-section')).toHaveCount(1)
  await expect(changes.getByTestId('inline-thread')).toHaveAttribute('data-line', '42')
  await expect(changes.getByTestId('inline-thread')).toBeInViewport()
  expect(pageErrors).toEqual([])
})

test('shows the changes of a pull request, the changes since the last ProPR review and the new commits of a push', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openCartFromList(page)
  await page.getByTestId('pr-tab-changes').click()
  await expect(page).toHaveURL(/[?&]tab=changes(&|$)/)

  const changes = page.getByTestId('pr-panel-changes')
  const sections = changes.getByTestId('browser-diff-section')
  const section = (path: string) => changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
  await expect(sections).toHaveCount(5)
  await expect(changes.getByTestId('changes-source-notice')).toHaveCount(0)
  await expect(section('src/pricing.ts').getByTestId('diff-file-original-path')).toHaveText('from src/prices.ts')
  await expect(section('src/cart.ts').getByTestId('diff-file-counts')).toHaveAttribute('aria-label', '2 lines added, 1 line removed')
  await expect(section('src/cart.ts').getByTestId('diff-file-provider-link'))
    .toHaveAttribute('href', 'https://git.example.com/acme/shop/src/commit/a1b2c3de5b61f6ae984412a919e66e3249cca770/src/cart.ts')
  await expect(section('src/legacy-coupons.ts').getByTestId('diff-file-provider-link')).toHaveCount(0)
  await expect(section('src/cart.ts')).toContainText('applyDiscount(cart, subtotal)')

  // The newest review of Acme Corp covered the current head, so nothing changed since then.
  const comparison = changes.getByTestId('changes-comparison')
  await expect(comparison.locator('option')).toHaveText(['All changes', 'Since the last ProPR review', 'Since my last review'])
  await comparison.selectOption('lastReview')
  await expect(changes.getByTestId('retained-empty')).toContainText('No file changed since the last ProPR review.')
  await changes.getByTestId('changes-show-all').click()
  await expect(sections).toHaveCount(5)
  await expect(comparison).toHaveValue('all')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })

  // A push gives the pull request a new head commit. The refreshed state carries it, and the tab offers the new commits.
  const pushed = await page.evaluate(async () => {
    const query = new URLSearchParams({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' })
    return (await fetch(`/api/__mock/pull-requests/view/push?${query}`, { method: 'POST' })).status
  })
  expect(pushed).toBe(200)
  await page.getByTestId('pr-view-refresh').click()
  const newCommits = changes.getByTestId('changes-new-commits')
  await expect(newCommits).toContainText('The pull request has new commits.')
  await expect(section('src/cart.ts')).not.toContainText('The discount is rounded to cents.')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-new-commits-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-new-commits-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })

  await changes.getByTestId('changes-load-new-commits').click()
  await expect(newCommits).toHaveCount(0)
  await expect(section('src/cart.ts')).toContainText('The discount is rounded to cents.')
  await expect(section('src/cart.ts').getByTestId('diff-file-provider-link')).toHaveAttribute('href', /\/src\/commit\/a1b2c3de5b61f6ae984412a919e66e3200000001\/src\/cart\.ts$/)

  // Since the last ProPR review, only the file of the push changed.
  await comparison.selectOption('lastReview')
  await expect(sections).toHaveCount(1)
  await expect(section('src/cart.ts')).toContainText('The discount is rounded to cents.')
  await expect(comparison).toHaveValue('lastReview')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-since-review-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/pr-view-changes-since-review-1280.png` })
  expect(pageErrors).toEqual([])
})

test('colours the code of the diffs and shows the suggested fixes of ProPR in the conversation and in the changes', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await page.route('https://git.example.com/**', (route) => route.fulfill({ status: 404, body: '' }))
  await login(page)
  await openCartFromList(page)

  // The fixes stand in boxes of their own, coloured in the language of the file of their thread.
  const conversation = page.getByTestId('pr-panel-conversation')
  const threads = conversation.getByTestId('conversation-stream').getByTestId('retained-thread')
  const cartFix = threads.filter({ hasText: 'An unknown code removes a discount' }).getByTestId('suggested-change')
  await expect(cartFix).toContainText('Suggested change')
  await expect(cartFix.getByTestId('suggested-change-code')).toHaveAttribute('data-language', 'typescript')
  await expect(cartFix.locator('.hljs-keyword').first()).toHaveText('if')
  const discountsFix = threads.filter({ hasText: 'A code with a negative percentage' }).getByTestId('suggested-change')
  await expect(discountsFix.locator('.hljs-keyword').first()).toHaveText('return')
  await expect(conversation).not.toContainText('propr-suggested-fix')
  await cartFix.scrollIntoViewIfNeeded()
  await screenshots(page, 'pr-view-suggested-change-conversation')

  await page.getByTestId('pr-tab-changes').click()
  const changes = page.getByTestId('pr-panel-changes')
  const section = (path: string) => changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
  const line = (path: string, text: string) => section(path).locator('.d2h-code-line-ctn', { hasText: text })

  // A block comment and a template string over two lines colour their second line as well, in both layouts.
  for (const layout of ['line-by-line', 'side-by-side']) {
    await changes.getByTestId(`diff-mode-${layout}`).click()
    await expect(line('src/discounts.ts', 'and expires at the end of its day.').locator('.hljs-comment')).toHaveCount(1)
    await expect(line('src/discounts.ts', 'further notice').locator(':scope > .hljs-string')).toContainText('until')
    await expect(line('src/discounts.ts', 'export function describe').locator('.hljs-keyword').first()).toHaveText('export')
    // A changed line keeps its word marks between the coloured tokens.
    const changed = line('src/cart.ts', 'return subtotal - discount').last()
    await expect(changed.locator('ins')).toHaveCount(1)
    await expect(changed.locator('.hljs-keyword').first()).toHaveText('return')
    // The row scrolls into view with its start, so a side of the Split layout keeps its line numbers in place.
    await line('src/discounts.ts', 'and expires at the end of its day.')
      .evaluate((element) => element.closest('tr')?.scrollIntoView({ block: 'center', inline: 'start' }))
    await screenshots(page, `pr-view-diff-highlighting-${layout}`)
  }

  // The thread at the line of the finding shows the same box inside the diff.
  const inline = section('src/cart.ts').getByTestId('inline-thread')
  await expect(inline.getByTestId('suggested-change').locator('.hljs-keyword').first()).toHaveText('if')
  await inline.scrollIntoViewIfNeeded()
  await screenshots(page, 'pr-view-suggested-change-inline')
  expect(pageErrors).toEqual([])
})

async function screenshots(page: Page, name: string) {
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })
}

test('marks files as reviewed, keeps the marks after a reload and shows the files that changed since the review', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  const saved = () => page.waitForResponse((response) => response.request().method() === 'PUT' && response.url().includes('/pull-requests/view/review-marks'))
  await login(page)
  await openCartFromList(page)
  await page.getByTestId('pr-tab-changes').click()

  const changes = page.getByTestId('pr-panel-changes')
  const sections = changes.getByTestId('browser-diff-section')
  const section = (path: string) => changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
  const treeBox = (path: string) => changes.locator(`#browser-file-pane [data-testid="review-mark-checkbox"][data-review-path="${path}"]`)
  const counter = changes.getByTestId('changes-review-count')
  await expect(sections).toHaveCount(5)
  await expect(counter).toHaveText('0 / 5 reviewed')

  // In the narrowest file tree, the file names truncate and every checkbox stays inside the tree.
  const splitter = changes.getByTestId('browser-splitter')
  await splitter.focus()
  await page.keyboard.press('Home')
  const filePane = changes.locator('#browser-file-pane')
  await expect.poll(async () => Math.round((await filePane.boundingBox())!.width)).toBeLessThan(200)
  const paneBox = (await filePane.boundingBox())!
  const boxes = await changes.locator('#browser-file-pane [data-testid="review-mark-checkbox"]').evaluateAll((elements) =>
    elements.map((element) => element.getBoundingClientRect().right))
  expect(boxes).toHaveLength(7)
  expect(boxes.every((right) => right <= paneBox.x + paneBox.width)).toBe(true)
  await screenshots(page, 'pr-view-marks-narrow-tree')
  await splitter.dblclick()

  // A file marked in its header shows its header alone, and its folder shows that some of its files are reviewed.
  let save = saved()
  await section('src/discounts.ts').getByTestId('review-mark-checkbox').click()
  await expect(section('src/discounts.ts')).toHaveAttribute('data-collapsed', '')
  await expect(section('src/discounts.ts').getByTestId('diff-file-reviewed')).toHaveText('Reviewed')
  await expect(treeBox('src')).toHaveAttribute('aria-checked', 'mixed')
  await expect(counter).toHaveText('1 / 5 reviewed')
  expect((await save).status()).toBe(204)
  await screenshots(page, 'pr-view-marks-mixed-folder')

  save = saved()
  await treeBox('src/cart.ts').click()
  await expect(section('src/cart.ts')).toHaveAttribute('data-collapsed', '')
  await expect(counter).toHaveText('2 / 5 reviewed')
  expect((await save).status()).toBe(204)

  // The marks stay after a reload, and the chevron opens a reviewed file.
  await page.reload()
  await expect(counter).toHaveText('2 / 5 reviewed')
  await expect(section('src/cart.ts')).toHaveAttribute('data-collapsed', '')
  await expect(section('src/discounts.ts')).toHaveAttribute('data-collapsed', '')
  await screenshots(page, 'pr-view-marks-collapsed')
  await section('src/cart.ts').getByTestId('diff-file-collapse').click()
  await expect(section('src/cart.ts')).toContainText('applyDiscount(cart, subtotal)')

  // A push changes src/cart.ts. After the new commits, its mark is outdated, and the mark of src/discounts.ts applies.
  const pushed = await page.evaluate(async () => {
    const query = new URLSearchParams({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' })
    return (await fetch(`/api/__mock/pull-requests/view/push?${query}`, { method: 'POST' })).status
  })
  expect(pushed).toBe(200)
  await page.getByTestId('pr-view-refresh').click()
  await changes.getByTestId('changes-load-new-commits').click()
  await expect(section('src/cart.ts')).toContainText('The discount is rounded to cents.')
  await expect(section('src/cart.ts').getByTestId('diff-file-outdated')).toHaveText('Changed since your review')
  await expect(changes.locator('[data-testid="retained-file-item"][data-file-path="src/cart.ts"] [data-testid="retained-file-outdated"]')).toBeVisible()
  await expect(section('src/discounts.ts')).toHaveAttribute('data-collapsed', '')
  await expect(counter).toHaveText('1 / 5 reviewed')
  await screenshots(page, 'pr-view-marks-outdated')

  // Since the last review of the user, and since the original head commit, only the pushed file changed.
  const comparison = changes.getByTestId('changes-comparison')
  const original = 'a1b2c3de5b61f6ae984412a919e66e3249cca770'
  await expect(comparison.locator('option[value="myReview"]')).toBeEnabled()
  await expect(comparison.locator('option')).toHaveText([
    'All changes', 'Since the last ProPR review', 'Since my last review', 'a1b2c3d · Validate the cart total before the checkout starts',
  ])
  await comparison.selectOption('myReview')
  await expect(sections).toHaveCount(1)
  await expect(section('src/cart.ts')).toContainText('The discount is rounded to cents.')
  await expect(counter).toHaveText('0 / 1 reviewed')
  await comparison.selectOption(`revision:${original}`)
  await expect(comparison).toHaveValue(`revision:${original}`)
  await expect(sections).toHaveCount(1)
  await expect(section('src/cart.ts')).toBeVisible()
  expect(pageErrors).toEqual([])
})

test('offers to refresh the pull request list for a pull request that ProPR does not know', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  const query = new URLSearchParams({ provider: 'forgejo', host: 'https://git.example.com', repository: '99', number: '5', clientId: '1' })
  await page.goto('/pull-requests/view?' + query)
  await expect(page.getByTestId('pr-view-not-found')).toBeVisible()

  const offer = page.getByTestId('pr-view-refresh-list')
  const refreshed = page.waitForRequest((request) => request.url().endsWith('/pull-requests/refresh') && request.method() === 'POST')
  await offer.click()
  await refreshed
  await expect(offer).toBeDisabled()
  // The mock list refresh takes four seconds, and the view reads the list every three seconds.
  await expect(page.getByTestId('pr-view-refresh-list-message'))
    .toHaveText('The refreshed pull request list does not contain this pull request either.', { timeout: 15_000 })
  await expect(offer).toBeEnabled()

  // ProPR refuses a second refresh of the client within 30 seconds, so the view gives the time of the next possible refresh.
  await offer.click()
  await expect(page.getByTestId('pr-view-refresh-list-message'))
    .toHaveText(/^ProPR refreshed the pull request list a moment ago and started no new refresh\. Refresh the list again in \d+ seconds?\.$/, { timeout: 15_000 })
  expect(pageErrors).toEqual([])
})
