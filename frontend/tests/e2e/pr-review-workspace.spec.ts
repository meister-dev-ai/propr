// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const filePath = 'src/auth/middleware.ts'
const message = 'Validate the authorization token before reading claims.'
// The file threads of the conversation. The pull request appears only in the review history, so ProPR cannot read its
// conversation live and the conversation comes from the retained threads.
const threads = [{ threadId: 'thread-1', kind: 'file', filePath, line: 12, status: 'Closed', comments: [
  { commentId: 'ai-1', isAiAuthored: true, authorIdentity: 'ProPR', originatingJobId: 'review-1', body: message },
  { commentId: 'human-1', isAiAuthored: false, authorIdentity: 'Jane', body: 'Already tracked in the previous thread.' },
] }]
const findings = [{ id: 'finding-1', jobId: 'review-1', filePath, providerThreadId: 'thread-1', severity: 'Warning', coreTags: ['security'], disposition: 'Dismissed', rejectionReason: 'Redundant', message }]

/**
 * Opens the Changes tab of the large pull request of the mock data: 451 changed files at the revision rev-2, read
 * through the file list and the diffs of the PR view. The page replaces the conversation and the findings, and with
 * `unifiedDiff` also the diff of every file, in which the placeholder {path} stands for the requested file.
 */
async function openWorkspace(page: Page, overrides: Partial<{ threads: typeof threads; findings: typeof findings; unifiedDiff: string | null }> = {}): Promise<void> {
  await page.addInitScript(({ threads, findings, unifiedDiff }) => {
    const original = window.fetch.bind(window)
    const json = (data: unknown) => new Response(JSON.stringify(data), { headers: { 'Content-Type': 'application/json' } })
    window.fetch = async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, location.href)
      const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase()
      const view = url.pathname.match(/\/clients\/([^/]+)\/pull-requests\/view\/(threads|files|file-diff)$/)
      if (view) {
        if (method !== 'GET' || view[1] !== '1'
          || url.searchParams.get('repository') !== 'backend-service' || url.searchParams.get('number') !== '42') throw new Error('Unexpected pull request read scope.')
        if (view[2] === 'threads') return json({ source: 'retained', readAt: null, liveFailure: 'notCovered', threads })
        if (view[2] === 'file-diff') {
          if (url.searchParams.get('revision') !== 'rev-2') throw new Error('Unexpected diff revision.')
          if (unifiedDiff !== null) {
            const requested = url.searchParams.get('path') ?? ''
            return json({
              filePath: requested, originalPath: null, changeType: 'Modified', unifiedDiff: unifiedDiff.replaceAll('{path}', requested), isBinary: false,
              availability: 'Available', availabilityMessage: null, additions: null, deletions: null, revisionKey: 'rev-2', compareTo: null,
              source: 'live', readAt: null, liveFailure: null,
            })
          }
        }
        return original(input, init)
      }
      if (url.pathname.endsWith('/code-quality/findings')) {
        if (method !== 'GET' || url.searchParams.get('repositoryId') !== 'backend-service' || url.searchParams.get('pullRequestId') !== '42'
          || url.searchParams.get('clientId') !== '1' || url.searchParams.get('offset') !== '0') throw new Error('Unexpected finding read scope.')
        return json(findings)
      }
      return original(input, init)
    }
  }, { threads, findings, unifiedDiff: null, ...overrides })
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  const query = new URLSearchParams({ clientId: '1', providerScopePath: 'https://dev.azure.com/acme', providerProjectKey: 'proj-x', repositoryId: 'backend-service', pullRequestId: '42' })
  await page.goto('/pr-review?' + query)
  await page.getByTestId('pr-tab-changes').click()
}

test('aligns the back link with the title and keeps tab borders inside the toolbar', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 1920, height: 1080 })
  await openWorkspace(page)
  await page.evaluate(() => document.fonts.ready)

  for (const width of [1920, 1280, 390]) {
    await page.setViewportSize({ width, height: 1080 })
    for (const section of ['reviews', 'changes']) {
      await page.getByTestId('pr-tab-' + section).click()
      const geometry = await page.locator('.header-stack').evaluate(toolbar => {
        const back = toolbar.querySelector('.back-link')!.getBoundingClientRect()
        const title = toolbar.querySelector('.pr-title-row')!.getBoundingClientRect()
        const tabsElement = toolbar.querySelector<HTMLElement>('.pr-tabs')!
        const tabs = tabsElement.getBoundingClientRect()
        const buttons = Array.from(tabsElement.querySelectorAll('button'), button => {
          const bounds = button.getBoundingClientRect()
          return { top: bounds.top, bottom: bounds.bottom, right: bounds.right }
        })
        return {
          centers: Math.abs((back.top + back.bottom) / 2 - (title.top + title.bottom) / 2),
          titleGap: title.left - back.right,
          rem: Number.parseFloat(getComputedStyle(document.documentElement).fontSize),
          tabTop: tabs.top,
          tabBottom: tabs.bottom,
          tabRight: tabs.right,
          buttons,
          tabClientHeight: tabsElement.clientHeight,
          tabScrollHeight: tabsElement.scrollHeight,
        }
      })
      await page.screenshot({ path: 'test-results/pr-review-toolbar-' + width + '-' + section + '.png' })
      expect.soft(geometry.centers, 'Back link and title share the vertical center').toBeLessThanOrEqual(1)
      if (width >= 700) {
        expect.soft(geometry.titleGap, 'Back link and title have room between them').toBeGreaterThanOrEqual(geometry.rem)
        expect.soft(geometry.buttons.at(-1)!.right, 'The last tab fits inside the desktop toolbar').toBeLessThanOrEqual(geometry.tabRight)
      }
      for (const button of geometry.buttons) {
        expect.soft(button.top, 'The top tab border is visible').toBeGreaterThanOrEqual(geometry.tabTop)
        expect.soft(button.bottom, 'The bottom tab border is visible').toBeLessThanOrEqual(geometry.tabBottom)
      }
      expect.soft(geometry.tabScrollHeight, 'Tabs need no vertical scrolling').toBeLessThanOrEqual(geometry.tabClientHeight)
    }
  }
})

test('fills the viewport with independently scrolling panes and preserves comments and finding filters', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 1920, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await openWorkspace(page)
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('retained-file-item')).toHaveCount(451)
  await changes.getByLabel('Search files').fill('middleware')
  await changes.locator('[data-file-path="' + filePath + '"]').click()
  await expect(changes.getByTestId('retained-finding-badges')).toContainText('Security')
  await expect(changes.getByTestId('retained-finding-badges')).toContainText('Dismissed')
  await expect(changes.getByTitle('Recorded rejection reason: Redundant')).toHaveText('Duplicate')
  await expect(changes.getByTestId('inline-comment-human')).toContainText('Already tracked')
  await changes.getByTestId('browser-clear-filters').click()
  await expect(changes.getByLabel('Search files')).toHaveValue('')
  await expect(changes.getByTestId('retained-file-item')).toHaveCount(451)

  await page.getByTestId('installation-notices-trigger').click()
  await expect(page.getByTestId('usage-statistics-notice')).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('usage-statistics-notice')).toBeHidden()

  await page.getByTestId('license-expiry-trigger').click()
  await expect(page.getByTestId('license-expiry-notice')).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('license-expiry-notice')).toBeHidden()

  await expect(changes.getByTestId('browser-file-scroll')).toBeVisible()
  await expect(changes.getByTestId('browser-diff-scroll')).toBeVisible()
  await expect(page.locator('.header-row')).toBeVisible()
  await expect(page.locator('.pr-tabs')).toBeVisible()
  const geometry = await page.evaluate(() => {
    const files = document.querySelector<HTMLElement>('[data-testid="browser-file-scroll"]')!
    const diff = document.querySelector<HTMLElement>('[data-testid="browser-diff-scroll"]')!
    const toolbar = document.querySelector('.header-row')!.getBoundingClientRect()
    const tabs = document.querySelector('.pr-tabs')!.getBoundingClientRect()
    return { documentHeight: document.documentElement.scrollHeight, height: innerHeight, documentWidth: document.documentElement.scrollWidth, width: innerWidth, fileBottom: files.getBoundingClientRect().bottom,
      diffBottom: diff.getBoundingClientRect().bottom, toolbarTop: toolbar.top, tabsTop: tabs.top, fileScroll: files.scrollHeight > files.clientHeight, diffScroll: diff.scrollHeight > diff.clientHeight }
  })
  expect(geometry.documentHeight).toBeLessThanOrEqual(geometry.height + 1)
  expect(geometry.documentWidth).toBeLessThanOrEqual(geometry.width + 1)
  expect(Math.abs(geometry.fileBottom - geometry.diffBottom)).toBeLessThan(2)
  expect(geometry.height - geometry.diffBottom).toBeLessThan(24)
  // The tabs form their own row below the title and the line of the repository and branches.
  expect(geometry.tabsTop).toBeGreaterThan(geometry.toolbarTop)
  expect(geometry.tabsTop - geometry.toolbarTop).toBeLessThan(140)
  expect(geometry.toolbarTop).toBeLessThan(160)
  expect(geometry.fileScroll).toBe(true)
  expect(geometry.diffScroll).toBe(true)

  const filePane = changes.getByTestId('browser-file-scroll')
  const diffPane = changes.getByTestId('browser-diff-scroll')
  const documentPosition = () => page.evaluate(() => ({ x: scrollX, y: scrollY }))
  const initialDocumentPosition = await documentPosition()
  await filePane.hover()
  await page.mouse.wheel(0, 300)
  await expect.poll(() => filePane.evaluate(element => element.scrollTop)).toBe(300)
  expect(await diffPane.evaluate(element => element.scrollTop)).toBe(0)
  expect(await documentPosition()).toEqual(initialDocumentPosition)
  const fileTop = await filePane.evaluate(element => element.scrollTop)
  await diffPane.hover()
  await page.mouse.wheel(0, 300)
  await expect.poll(() => diffPane.evaluate(element => element.scrollTop)).toBe(300)
  expect(await filePane.evaluate(element => element.scrollTop)).toBe(fileTop)
  expect(await documentPosition()).toEqual(initialDocumentPosition)
  const diffTop = await diffPane.evaluate(element => element.scrollTop)
  await filePane.hover()
  await page.mouse.wheel(0, -(await filePane.evaluate(element => element.scrollHeight)))
  await expect.poll(() => filePane.evaluate(element => element.scrollTop)).toBe(0)
  expect(await diffPane.evaluate(element => element.scrollTop)).toBe(diffTop)
  expect(await documentPosition()).toEqual(initialDocumentPosition)
  await diffPane.hover()
  await page.mouse.wheel(0, -(await diffPane.evaluate(element => element.scrollHeight)))
  await expect.poll(() => diffPane.evaluate(element => element.scrollTop)).toBe(0)
  expect(await filePane.evaluate(element => element.scrollTop)).toBe(0)
  expect(await documentPosition()).toEqual(initialDocumentPosition)

  await changes.getByTestId('diff-mode-side-by-side').click()
  await expect(changes.getByTestId('diff-viewer').getByTestId('inline-thread')).toBeVisible()
  await expect(changes.getByTestId('diff-viewer').getByTestId('inline-comment-human')).toBeVisible()
  await changes.getByTestId('browser-more-filters').click()
  await changes.getByLabel('Filter finding kinds').selectOption('security')
  await changes.getByLabel('Filter finding outcomes').selectOption('duplicate')
  await expect(changes.getByTestId('retained-file-item')).toHaveCount(1)
  await expect(changes.getByTestId('diff-file-path')).toContainText(filePath)
  await expect(changes.getByTestId('browser-more-filters-chip')).toHaveText(['Kind: Security', 'Outcome: Duplicate'])
  await changes.getByTestId('browser-clear-filters').click()
  await expect(changes.getByTestId('browser-more-filters-chip')).toHaveCount(0)
  await changes.getByTestId('browser-more-filters').click()
  await expect(changes.getByLabel('Filter finding kinds')).toHaveValue('')
  await expect(changes.getByLabel('Filter finding outcomes')).toHaveValue('')
  await page.keyboard.press('Escape')
  await expect(changes.getByTestId('retained-file-item')).toHaveCount(451)
  await changes.getByTestId('diff-mode-line-by-line').click()
  await page.evaluate(() => document.fonts.ready)
  await page.screenshot({ path: 'test-results/pr-review-workspace-desktop.png' })
  expect(errors).toEqual([])
})

test('streams diffs in batches, narrows them to a folder or file, and resizes and hides the file tree', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  // The test streams every diff of the pull request several times and reloads the page, which takes longer than 30
  // seconds when other builds load the machine.
  test.slow()
  await page.setViewportSize({ width: 1920, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await openWorkspace(page)
  const changes = page.getByTestId('pr-panel-changes')
  const sections = changes.getByTestId('browser-diff-section')
  const diffPane = changes.getByTestId('browser-diff-scroll')

  // The filters fit into one row above the panes on a wide screen.
  const filterRow = await changes.getByTestId('browser-filter-row').boundingBox()
  expect(filterRow!.height).toBeLessThan(56)

  // Each section shows the diff of its own file.
  const sectionsWithoutTheirDiff = () => sections.evaluateAll(elements => elements.filter(element =>
    !(element.textContent ?? '').includes("export const source = '" + element.getAttribute('data-diff-file-path') + "'")).length)

  // The diff pane starts with the first batch of files and adds the next batch near its end, once the diffs of the
  // first batch have loaded.
  await expect(sections).toHaveCount(10)
  await expect(changes.getByTestId('browser-scope-count')).toHaveText('451 files')
  await expect.poll(sectionsWithoutTheirDiff).toBe(0)
  await diffPane.evaluate(element => { element.scrollTop = element.scrollHeight })
  await expect(sections).toHaveCount(20)
  await expect.poll(sectionsWithoutTheirDiff).toBe(0)

  // A folder shows all files below it; a file shows only that file.
  await changes.locator('[data-testid="retained-file-folder"][data-folder-path="src/billing"]').click()
  await expect(changes.getByTestId('browser-scope-path')).toHaveText('src/billing')
  await expect(changes.getByTestId('browser-scope-count')).toHaveText('150 files')
  await expect(sections).toHaveCount(10)
  await expect.poll(() => sections.evaluateAll(elements => elements.filter(element =>
    !(element.getAttribute('data-diff-file-path') ?? '').startsWith('src/billing/')).length)).toBe(0)
  await expect.poll(sectionsWithoutTheirDiff).toBe(0)
  await changes.locator('[data-testid="retained-file-item"][data-file-path="' + filePath + '"]').click()
  await expect(sections).toHaveCount(1)
  await expect(changes.getByTestId('diff-file-path')).toContainText(filePath)
  await changes.getByTestId('browser-show-all').click()
  await expect(changes.getByTestId('browser-scope-count')).toHaveText('451 files')

  // Dragging the splitter widens the file tree, and the width stays after a reload.
  const filePane = changes.locator('#browser-file-pane')
  const before = (await filePane.boundingBox())!.width
  const splitter = (await changes.getByTestId('browser-splitter').boundingBox())!
  await page.mouse.move(splitter.x + splitter.width / 2, splitter.y + splitter.height / 2)
  await page.mouse.down()
  await page.mouse.move(splitter.x + splitter.width / 2 + 200, splitter.y + splitter.height / 2, { steps: 5 })
  await page.mouse.up()
  await expect.poll(async () => Math.round((await filePane.boundingBox())!.width - before)).toBe(200)
  await page.reload()
  await page.getByTestId('pr-tab-changes').click()
  await expect.poll(async () => Math.round((await filePane.boundingBox())!.width - before)).toBe(200)

  // Hiding the file tree gives the diff pane the full width.
  const diffWidth = (await diffPane.boundingBox())!.width
  await changes.getByTestId('browser-tree-toggle').click()
  await expect(filePane).toBeHidden()
  await expect.poll(async () => (await diffPane.boundingBox())!.width).toBeGreaterThan(diffWidth + 400)
  await changes.getByTestId('browser-tree-toggle').click()
  await expect(filePane).toBeVisible()
  await page.screenshot({ path: 'test-results/pr-review-browser-stream.png' })
  expect(errors).toEqual([])
})

test('marks the files of a folder in one request and counts them among the files of the pull request', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 1920, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  let requests = 0
  const billingDiffs: string[] = []
  page.on('request', request => {
    if (request.method() === 'PUT' && request.url().includes('/pull-requests/view/review-marks')) requests += 1
    const path = new URL(request.url()).searchParams.get('path') ?? ''
    if (request.url().includes('/pull-requests/view/file-diff') && path.startsWith('src/billing/')) billingDiffs.push(path)
  })
  await openWorkspace(page)
  const changes = page.getByTestId('pr-panel-changes')
  const sections = changes.getByTestId('browser-diff-section')
  const counter = changes.getByTestId('changes-review-count')
  await expect(sections).toHaveCount(10)
  await expect(counter).toHaveText('0 / 451 reviewed')

  const saved = page.waitForResponse(response => response.request().method() === 'PUT' && response.url().includes('/pull-requests/view/review-marks'))
  await changes.locator('#browser-file-pane [data-testid="review-mark-checkbox"][data-review-path="src/billing"]').click()
  await expect(counter).toHaveText('150 / 451 reviewed')
  expect((await saved).status()).toBe(204)
  expect(requests).toBe(1)
  const stored = await page.evaluate(async () => {
    const query = new URLSearchParams({ provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'backend-service', number: '42' })
    const marks = await (await fetch(`/api/clients/1/pull-requests/view/review-marks?${query}`)).json() as { marks: { filePath: string }[] }
    return marks.marks.map(mark => mark.filePath)
  })
  expect(stored).toHaveLength(150)
  expect(stored.every(path => path.startsWith('src/billing/'))).toBe(true)

  // The reviewed files of the folder show their headers alone, so the diff pane lists all of them without loading a diff.
  await changes.locator('[data-testid="retained-file-folder"][data-folder-path="src/billing"]').click()
  await expect(changes.getByTestId('browser-scope-count')).toHaveText('150 files')
  const diffPane = changes.getByTestId('browser-diff-scroll')
  await expect.poll(async () => {
    await diffPane.evaluate(element => { element.scrollTop = element.scrollHeight })
    return sections.count()
  }).toBe(150)
  await expect.poll(() => sections.evaluateAll(elements => elements.filter(element => !element.hasAttribute('data-collapsed')).length)).toBe(0)
  expect(billingDiffs).toEqual([])

  await page.reload()
  await page.getByTestId('pr-tab-changes').click()
  await expect(counter).toHaveText('150 / 451 reviewed')
  expect(errors).toEqual([])
})

test('comments on a line of the large pull request at its revision', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 1920, height: 1080 })
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await openWorkspace(page)
  const changes = page.getByTestId('pr-panel-changes')
  const first = 'src/auth/file-000.ts'
  const file = changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${first}"]`)
  await expect(page.getByTestId('pr-account')).toHaveText('alice')

  const row = file.locator('tr', { has: page.locator('.line-num2', { hasText: /^\s*3\s*$/ }) })
  await row.locator('.d2h-code-line-ctn').hover()
  await row.getByTestId('diff-line-comment').click()
  const composer = file.getByTestId('line-composer')
  await composer.getByTestId('comment-composer-text').fill('Keep the default of this value.')
  // The mock refuses an anchor at another revision than rev-2 and lines outside the hunks of the file.
  const posted = page.waitForResponse(response => response.request().method() === 'POST' && response.url().includes('/pull-requests/view/comments'))
  await composer.getByTestId('comment-composer-submit').click()
  expect((await posted).status()).toBe(201)

  // The page answers the conversation with the retained threads, so the comment waits below its line for the provider to list it.
  const pending = file.getByTestId('pending-comment')
  await expect(pending).toContainText('Waiting for Azure DevOps to list the comment')
  await expect(pending).toContainText('Keep the default of this value.')
  expect(await pending.evaluate(element => element.closest('tr')?.previousElementSibling?.querySelector('.line-num2')?.textContent?.trim())).toBe('3')
  expect(errors).toEqual([])
})

test('keeps file selection and the diff reachable on a narrow screen without document scrolling', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 390, height: 844 })
  await openWorkspace(page)
  const changes = page.getByTestId('pr-panel-changes')
  await changes.getByRole('button', { name: /Files \(/ }).click()
  await changes.getByLabel('Search files').fill('middleware')
  await changes.locator('[data-file-path="' + filePath + '"]').click()
  await expect(changes.getByTestId('diff-viewer')).toBeVisible()
  await expect(changes.getByTestId('inline-comment-human')).toBeVisible()
  const threadBounds = await changes.getByTestId('inline-thread').boundingBox()
  expect(threadBounds).not.toBeNull()
  expect(threadBounds!.x + threadBounds!.width).toBeLessThanOrEqual(390)
  await page.getByTestId('installation-notices-trigger').click()
  await expect(page.getByTestId('usage-statistics-notice')).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('usage-statistics-notice')).toBeHidden()
  await page.getByTestId('license-expiry-trigger').click()
  await expect(page.getByTestId('license-expiry-notice')).toBeVisible()
  const noticeBounds = await page.getByTestId('license-expiry-notice').boundingBox()
  expect(noticeBounds).not.toBeNull()
  expect(noticeBounds!.x).toBeGreaterThanOrEqual(0)
  expect(noticeBounds!.x + noticeBounds!.width).toBeLessThanOrEqual(390)
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('license-expiry-notice')).toBeHidden()
  expect(await page.evaluate(() => document.documentElement.scrollHeight)).toBeLessThanOrEqual(844)
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
  await page.evaluate(() => document.fonts.ready)
  await page.screenshot({ path: 'test-results/pr-review-workspace-mobile.png' })
})

test('aligns Split rows across unequal changes and multiple threads after resizing the panes', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock authentication runtime.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  const lines = [2, 4, 5, 8, 8, 32, 33]
  const expectedPairs = [[2, 2], [4, null], [5, null], [8, 8], [8, 8], [32, 32], [33, 33]]
  const mixedThreads = lines.map((line, index) => ({
    threadId: 'mixed-thread-' + index, kind: 'file', filePath, line, status: 'Active', comments: [{
      commentId: 'mixed-comment-' + index, isAiAuthored: index % 2 === 0,
      authorIdentity: index % 2 === 0 ? 'ProPR' : 'Jane', originatingJobId: 'review-1',
      body: ('Check the retained comment alignment after resizing. '.repeat(index + 1))
        + '\n\n' + 'UnbrokenText'.repeat(30),
    }],
  }))
  // Line 9 is long enough to wrap, so the wrapped Split layout has rows of different heights on its two sides.
  const mixedDiff = ['--- a/' + filePath, '+++ b/' + filePath,
    '@@ -1,8 +1,9 @@', ' context1', '-old2', '-old3', '+new2', ' context4', '+new4', '+new5',
    ' context5', '-old6', ' context7', ' context8', '+new9 ' + 'wrapped '.repeat(60),
    '@@ -30,4 +31,3 @@', ' context30', '-old31', '-old32', '+new32', ' context33'].join('\n')
  await openWorkspace(page, { threads: mixedThreads, findings: [], unifiedDiff: mixedDiff })
  const changes = page.getByTestId('pr-panel-changes')
  await changes.getByLabel('Search files').fill('middleware')
  await changes.locator('[data-file-path="' + filePath + '"]').click()
  await changes.getByTestId('diff-mode-side-by-side').click()
  await expect(changes.getByTestId('diff-viewer').getByTestId('inline-thread')).toHaveCount(lines.length)

  const geometry = () => changes.getByTestId('diff-viewer').evaluate(element => {
    const sides = element.querySelectorAll<HTMLElement>('.d2h-file-side-diff')
    const oldRows = [...sides[0]!.querySelectorAll('tr')]
    const newRows = [...sides[1]!.querySelectorAll('tr')]
    const widgets = [...element.querySelectorAll<HTMLElement>('[data-testid="inline-thread"]')]
    function anchorLine(row: Element | null | undefined): number | null {
      let previous = row?.previousElementSibling
      while (previous?.classList.contains('d2h-inline-thread-row')) previous = previous.previousElementSibling
      const number = previous?.querySelector('.d2h-code-side-linenumber')?.textContent?.trim()
      return number ? Number(number) : null
    }
    return {
      oldCount: oldRows.length, newCount: newRows.length,
      alignmentDelta: Math.max(...newRows.map((row, index) => Math.abs(row.getBoundingClientRect().top - (oldRows[index]?.getBoundingClientRect().top ?? -10000)))),
      heightDelta: Math.max(...newRows.map((row, index) => Math.abs(row.getBoundingClientRect().height - (oldRows[index]?.getBoundingClientRect().height ?? -10000)))),
      widthOverflow: Math.max(...widgets.map(widget => widget.getBoundingClientRect().right - widget.closest('.d2h-file-side-diff')!.getBoundingClientRect().right)),
      sideOverflow: Math.max(...[...sides].map(side => side.scrollWidth - side.clientWidth)),
      tallestRow: Math.max(...newRows.filter(row => !row.classList.contains('d2h-inline-thread-row')).map(row => row.getBoundingClientRect().height)),
      spacerPairs: widgets.every(widget => oldRows[newRows.indexOf(widget.closest('tr')!)]?.classList.contains('d2h-inline-thread-spacer')),
      anchorPairs: widgets.map(widget => {
        const row = widget.closest('tr')!
        return [anchorLine(row), anchorLine(oldRows[newRows.indexOf(row)])]
      }),
    }
  })

  for (const width of [1600, 1000]) {
    await page.setViewportSize({ width, height: 1000 })
    await expect.poll(async () => {
      const bounds = await geometry()
      return {
        rowCountsMatch: bounds.oldCount === bounds.newCount,
        rowTopsMatch: bounds.alignmentDelta < 1,
        rowHeightsMatch: bounds.heightDelta < 1,
        commentsFit: bounds.widthOverflow <= 1,
        spacerPairs: bounds.spacerPairs,
        anchorPairs: bounds.anchorPairs,
      }
    }).toEqual({
      rowCountsMatch: true, rowTopsMatch: true, rowHeightsMatch: true, commentsFit: true,
      spacerPairs: true, anchorPairs: expectedPairs,
    })
  }
  expect((await geometry()).sideOverflow, 'The long line needs horizontal scrolling without wrapping').toBeGreaterThan(1)

  // Wrapped lines make a row taller on one side, and the row beside it takes the same height.
  await changes.getByTestId('diff-wrap').click()
  await expect(changes.getByTestId('diff-wrap')).toHaveAttribute('aria-pressed', 'true')
  for (const width of [1600, 1000]) {
    await page.setViewportSize({ width, height: 1000 })
    await expect.poll(async () => {
      const bounds = await geometry()
      return {
        rowCountsMatch: bounds.oldCount === bounds.newCount,
        rowTopsMatch: bounds.alignmentDelta < 1,
        rowHeightsMatch: bounds.heightDelta < 1,
        noHorizontalScrolling: bounds.sideOverflow <= 1,
        wrapped: bounds.tallestRow > 40,
        anchorPairs: bounds.anchorPairs,
      }
    }).toEqual({
      rowCountsMatch: true, rowTopsMatch: true, rowHeightsMatch: true, noHorizontalScrolling: true, wrapped: true, anchorPairs: expectedPairs,
    })
  }
  await page.screenshot({ path: 'test-results/pr-review-wrapped-split.png' })
})
