// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

// The message of a start or a stop stands in the line below the row of the pull request.
function messageOf(row: Locator): Locator {
  return row.locator('xpath=following-sibling::tr[1]').getByTestId('pull-request-action-message')
}

async function openPullRequests(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  await expect(page.getByRole('heading', { name: 'Pull Requests' })).toBeVisible()
}

test('lists the open pull requests of all clients and filters them', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await openPullRequests(page)

  const rows = page.getByTestId('pull-request-row')
  await expect(rows).toHaveCount(4)
  const cart = rows.filter({ hasText: 'Validate the cart total' })
  await expect(cart.getByTestId('pull-request-build')).toHaveAttribute('aria-label', 'Build failed')
  await expect(cart.getByTestId('pull-request-votes')).toHaveText('Changes requested')
  await expect(cart.getByTestId('pull-request-clients')).toHaveText('2 clients')
  await expect(cart.getByTestId('pull-request-review')).toHaveText('Reviewed')
  await expect(page.getByTestId('pull-requests-failure')).toContainText('umbrella/infra')
  await expect(page.getByTestId('pull-requests-client').filter({ hasText: 'Umbrella Corp' })).toContainText('1 failure')
  await expect(page.getByTestId('pull-requests-client').filter({ hasText: 'Acme Corp' })).not.toContainText('failure')

  await page.getByTestId('pull-requests-state-merged').click()
  await expect(rows).toHaveCount(5)
  await page.getByTestId('pull-requests-repository').click()
  await page.getByTestId('pull-requests-repository-search').fill('shop')
  await page.getByTestId('pull-requests-repository-panel').getByRole('checkbox', { name: 'acme/shop' }).check()
  await expect(rows).toHaveCount(3)
  await expect(page.getByTestId('pull-requests-repository')).toHaveText('acme/shop')
  // A second repository adds its pull requests, and both stay in the address.
  await page.getByTestId('pull-requests-repository-search').fill('')
  await page.getByTestId('pull-requests-repository-panel').getByRole('checkbox', { name: 'acme/billing' }).check()
  await expect(page.getByTestId('pull-requests-repository')).toHaveText('2 selected')
  await expect(rows.filter({ hasText: 'acme/billing' }).first()).toBeVisible()
  await expect(rows.filter({ hasText: 'acme/shop' }).first()).toBeVisible()
  await expect.poll(() => new URL(page.url()).searchParams.getAll('repository')).toEqual(['acme/billing', 'acme/shop'])
  await page.screenshot({ path: 'test-results/pull-requests-repositories.png', fullPage: true })
  await page.getByTestId('pull-requests-repository-panel').getByRole('checkbox', { name: 'acme/billing' }).uncheck()
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('pull-requests-repository-panel')).toHaveCount(0)
  await page.getByTestId('pull-requests-more-filters').click()
  await page.getByTestId('pull-requests-votes').selectOption('approved')
  await expect(rows).toHaveCount(1)
  await expect(page.getByTestId('pull-requests-more-filters-count')).toHaveText('1')
  await expect(page.getByTestId('pull-requests-more-filters-chip')).toHaveText('Votes: Approved')
  await expect(rows.first()).toContainText('Add the order history page')

  await page.getByTestId('pull-requests-clear-filters').click()
  await expect(rows).toHaveCount(4)
  await page.getByTestId('pull-requests-search').fill('#1187')
  await expect(rows).toHaveCount(1)
  await expect(rows.first()).toContainText('Show the pull requests of all clients in one list')

  await page.getByTestId('pull-requests-search').fill('')
  await page.getByTestId('pull-requests-client').filter({ hasText: 'Umbrella Corp' }).click()
  await expect(rows).toHaveCount(2)
  await page.screenshot({ path: 'test-results/pull-requests-umbrella.png', fullPage: true })
  expect(pageErrors).toEqual([])
})

test('refreshes on request and names the wait for a second refresh', async ({ page }) => {
  await openPullRequests(page)
  await page.screenshot({ path: 'test-results/pull-requests.png', fullPage: true })

  await page.getByTestId('pull-requests-refresh').click()
  await expect(page.getByTestId('pull-requests-refresh-state')).toHaveText('Reading pull requests…')
  await expect(page.getByTestId('pull-requests-refresh-state')).toHaveText(/Updated/, { timeout: 15_000 })

  await page.getByTestId('pull-requests-refresh').click()
  await expect(page.getByTestId('pull-requests-notice')).toContainText('Refresh again in')
})

test('starts a review in the chosen client, stops it and marks the paused pull request', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await openPullRequests(page)
  const rows = page.getByTestId('pull-request-row')

  const stopped = rows.filter({ hasText: 'retry payment webhooks' })
  await expect(stopped.getByTestId('pull-request-paused'))
    .toHaveAttribute('title', 'A user stopped the review in Umbrella Corp. In this client, ProPR starts no automatic review of this pull request until the next push.')

  const draft = rows.filter({ hasText: 'Move invoice numbering' })
  await expect(draft.getByTestId('pull-request-stop')).toHaveCount(0)
  await draft.getByTestId('pull-request-start').click()
  await expect(messageOf(draft)).toHaveText('Review queued.')
  await expect(draft.getByTestId('pull-request-review')).toHaveText('Queued')

  await draft.getByTestId('pull-request-stop').click()
  await expect(messageOf(draft))
    .toHaveText('Review stopped. ProPR starts no automatic review of this pull request until the next push.')
  await expect(draft.getByTestId('pull-request-review')).toHaveText('Stopped')
  await expect(draft.getByTestId('pull-request-paused')).toHaveAttribute('title', 'A user stopped the review. ProPR starts no automatic review of this pull request until the next push.')
  await expect(draft.getByTestId('pull-request-stop')).toHaveCount(0)

  const cart = rows.filter({ hasText: 'Validate the cart total' })
  await cart.getByTestId('pull-request-start').click()
  await expect(cart.getByTestId('pull-request-start-client')).toHaveText(['Acme Corp', 'Umbrella Corp'])
  await cart.getByTestId('pull-request-start-client').filter({ hasText: 'Umbrella Corp' }).click()
  await expect(messageOf(cart)).toHaveText('Review queued in Umbrella Corp.')
  await expect(cart.getByTestId('pull-request-review')).toHaveText('Queued')

  // Starting the review in Umbrella Corp ends the pause that the stop of #39 recorded there.
  await stopped.getByTestId('pull-request-start').click()
  await stopped.getByTestId('pull-request-start-client').filter({ hasText: 'Umbrella Corp' }).click()
  await expect(messageOf(stopped)).toHaveText('Review queued in Umbrella Corp.')
  await expect(stopped.getByTestId('pull-request-paused')).toHaveCount(0)

  await page.screenshot({ path: 'test-results/pull-requests-actions.png', fullPage: true })

  // The message of a successful action disappears after about 8 seconds.
  await expect(page.getByTestId('pull-request-action-message')).toHaveCount(0, { timeout: 12_000 })
  expect(pageErrors).toEqual([])
})

// The review buttons and the link to the provider stay on one line in an actions column of fixed width, so the link to
// the provider has the same position in every row, also in a row with a pause marker and a running review. Every row
// has the same height, because the title and the second line of a row do not wrap.
test('keeps the actions of every row on one line, the link to the provider in one position and the rows at one height', async ({ page }) => {
  await page.setViewportSize({ width: 1600, height: 900 })
  await openPullRequests(page)
  const rows = page.getByTestId('pull-request-row')
  const stopped = rows.filter({ hasText: 'retry payment webhooks' })
  await expect(stopped.getByTestId('pull-request-paused')).toBeVisible()
  const heightBefore = (await stopped.boundingBox())!.height
  await stopped.getByTestId('pull-request-start').click()
  await stopped.getByTestId('pull-request-start-client').filter({ hasText: 'Acme Corp' }).click()
  await expect(stopped.getByTestId('pull-request-stop')).toBeVisible()
  await expect(messageOf(stopped)).toHaveText('Review queued in Acme Corp.')
  // The message stands below the row, so the row keeps its height.
  expect(Math.abs((await stopped.boundingBox())!.height - heightBefore)).toBeLessThan(1)

  for (const width of [1600, 1280]) {
    await page.setViewportSize({ width, height: 900 })
    await expect(stopped.getByTestId('pull-request-stop')).toBeVisible()
    await expect(stopped.getByTestId('pull-request-start')).toBeVisible()
    const viewEdges: number[] = []
    for (const row of await rows.all()) {
      const view = (await row.getByTestId('pull-request-provider-link').boundingBox())!
      viewEdges.push(Math.round(view.x + view.width))
      for (const action of await row.locator('[data-testid="pull-request-stop"], [data-testid="pull-request-start"]').all()) {
        const box = (await action.boundingBox())!
        expect(Math.abs((box.y + box.height / 2) - (view.y + view.height / 2))).toBeLessThan(4)
      }
    }
    expect(new Set(viewEdges).size).toBe(1)
    const heights = await rows.evaluateAll((elements) => elements.map((element) => Math.round(element.getBoundingClientRect().height)))
    expect(new Set(heights).size, heights.join(', ')).toBe(1)
    if (width === 1600) {
      // At 1600 pixels every author name of the mock data is shown in full on one line.
      for (const authorCell of await page.locator('td.pr-author').all()) {
        const shown = await authorCell.evaluate((cell) => {
          const name = cell.firstElementChild as HTMLElement
          const range = document.createRange()
          range.selectNodeContents(name)
          return {
            lines: new Set([...range.getClientRects()].map((rect) => Math.round(rect.top))).size,
            truncated: name.scrollWidth > name.clientWidth,
          }
        })
        expect(shown, await authorCell.innerText()).toEqual({ lines: 1, truncated: false })
      }
    }
    const tableWidth = await page.getByTestId('pull-requests-table').evaluate((table) => table.getBoundingClientRect().width)
    const containerWidth = await page.getByTestId('pull-requests-table').evaluate((table) => table.parentElement!.getBoundingClientRect().width)
    expect(tableWidth).toBeLessThanOrEqual(containerWidth + 1)
    await page.screenshot({ path: `test-results/pull-requests-actions-${width}.png`, fullPage: true })
    await stopped.screenshot({ path: `test-results/pull-requests-actions-row-${width}.png` })
  }
})
