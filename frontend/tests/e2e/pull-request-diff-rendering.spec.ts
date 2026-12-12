// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Locator, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const HANDBOOK = { provider: 'github', host: 'https://github.com', repository: 'acme/handbook', number: '9' }
const HEAD = '8b2d4f6a1c3e40516273849a0b1c2d3e4f5061dd'

// The image of the Markdown file, which the browser loads from the provider at the head commit.
const RELEASE_FLOW = '<svg xmlns="http://www.w3.org/2000/svg" width="360" height="72"><rect width="360" height="72" rx="8" fill="#1f2937"/>'
  + '<text x="20" y="44" font-family="sans-serif" font-size="20" fill="#e5e7eb">Freeze → Checks → Tag → Notes</text></svg>'

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

async function openHandbook(page: Page) {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...HANDBOOK, clientId: '1' }))
  await expect(page.getByTestId('pr-view-title')).toHaveText('Describe the release process in the handbook')
}

async function openChanges(page: Page) {
  await page.getByTestId('pr-tab-changes').click()
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('browser-diff-section').first()).toBeVisible()
  return changes
}

const section = (changes: Locator, path: string) => changes.locator(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
const conversationThread = (page: Page, text: string) =>
  page.getByTestId('pr-panel-conversation').getByTestId('retained-thread').filter({ hasText: text })

// A box or a frame whose content is wider than the box is clipped. The rendered Markdown and the suggested changes
// scroll inside their own frames, so the page itself does not scroll sideways.
async function expectNoHorizontalPageScroll(page: Page) {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
  expect(overflow).toBeLessThanOrEqual(0)
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The requests to the mock providers are answered here, so the test sends no request to the example hosts. The routes
  // belong to the browser context, because the service worker of the mocks sends the image requests of the page. The
  // route registered last is asked first.
  await page.context().route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
  await page.context().route(/^https:\/\/github\.com\/acme\/handbook\/raw\//, (route) =>
    route.fulfill({ status: 200, contentType: 'image/svg+xml', body: RELEASE_FLOW }))
})

test('renders a changed Markdown file with its changed words marked and switches to the source diff', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openHandbook(page)
  const changes = await openChanges(page)

  // The code of the script is coloured in its language.
  const script = section(changes, 'scripts/publish.ts')
  await expect(script.locator('.d2h-code-line-ctn', { hasText: 'const notes = await readNotes(version)' }).locator('.hljs-keyword').first()).toHaveText('const')

  // The Markdown file shows its changed parts rendered, with the changed words marked.
  const releasing = section(changes, 'docs/releasing.md')
  const rendered = releasing.getByTestId('markdown-diff')
  await expect(rendered).toHaveAttribute('data-mode', 'changes')
  await expect(releasing.getByTestId('markdown-view-changes')).toHaveAttribute('aria-pressed', 'true')
  await expect(releasing.locator('.d2h-wrapper')).toHaveCount(0)
  await expect(rendered.getByTestId('markdown-diff-partial')).toBeVisible()
  await expect(rendered.getByTestId('markdown-diff-lines')).toHaveText(['Lines 1–14', 'Lines 33–45'])
  const [first, second] = [rendered.getByTestId('markdown-diff-body').nth(0), rendered.getByTestId('markdown-diff-body').nth(1)]
  await expect(first.locator('h1')).toHaveText('Releasing the handbook')
  await expect(first.locator('del').first()).toHaveText('Monday')
  await expect(first.locator('ins').first()).toHaveText('Tuesday')
  await expect(first.locator('p').nth(1).locator('ins')).toHaveText('The release manager announces the date in the team channel one week ahead.')
  await expect(first.locator('ol > li').nth(3).locator('ins')).toHaveText('Publish the notes.')
  await expect(second.locator('pre code del')).toHaveText('production')
  await expect(second.locator('pre code ins')).toHaveText('release')
  const checks = second.locator('tbody tr').filter({ hasText: 'Checks' })
  await expect(checks.locator('del')).toHaveText('20')
  await expect(checks.locator('ins')).toHaveText('35')
  await expect(second.locator('tbody tr').filter({ hasText: 'Notes' }).locator('ins')).toHaveCount(3)
  await expect(second.locator('p > del')).toHaveText('The old upload script is no longer used.')

  // A relative link opens the file on the provider, and a relative image loads from the provider, both at the head commit.
  await expect(first.getByRole('link', { name: 'the checklist' }))
    .toHaveAttribute('href', `https://github.com/acme/handbook/blob/${HEAD}/docs/checklist.md`)
  const image = second.locator('img')
  await expect(image).toHaveAttribute('src', `https://github.com/acme/handbook/raw/${HEAD}/docs/images/release-flow.png`)
  // The image loads lazily, once it comes into view.
  await image.scrollIntoViewIfNeeded()
  await expect.poll(() => image.evaluate((element: HTMLImageElement) => element.naturalWidth)).toBeGreaterThan(0)

  // An added Markdown file renders as a whole, without the note on changed parts.
  const changelog = section(changes, 'CHANGELOG.md')
  await expect(changelog.getByTestId('markdown-diff-partial')).toHaveCount(0)
  await expect(changelog.locator('[data-testid="markdown-diff-body"] h1 ins')).toHaveText('Changelog')
  await expect(changelog.locator('[data-testid="markdown-diff-body"] strong ins')).toHaveText('three')

  await expectNoHorizontalPageScroll(page)
  await screenshots(page, releasing, 'diff-rendering-markdown-changes')
  await screenshots(page, rendered.getByTestId('markdown-diff-part').nth(1), 'diff-rendering-markdown-changes-second-part')

  // The result shows the rendered text after the change without marks.
  await releasing.getByTestId('markdown-view-result').click()
  await expect(rendered).toHaveAttribute('data-mode', 'result')
  await expect(rendered.locator('ins, del')).toHaveCount(0)
  await expect(first).toContainText('Each release starts on a Tuesday and takes three days.')

  // The source diff shows the diff of the Markdown source, coloured as Markdown, and the choice stays per file.
  await releasing.getByTestId('markdown-view-source').click()
  await expect(releasing.getByTestId('markdown-diff')).toHaveCount(0)
  await expect(releasing.locator('.d2h-code-line-ctn', { hasText: '# Releasing the handbook' }).first()).toBeVisible()
  await expect(releasing.locator('.d2h-code-line-ctn', { hasText: '## Steps' }).first().locator('.hljs-section')).toHaveCount(1)
  await expect(changelog.getByTestId('markdown-diff')).toBeVisible()
  await screenshots(page, releasing, 'diff-rendering-markdown-source')

  // The highlighted script, for the screenshot of the coloured code.
  await screenshots(page, script, 'diff-rendering-highlighted-code')
  expect(pageErrors).toEqual([])
})

test('shows suggested changes in boxes, as code in the conversation and as a diff against the commented lines in the changes', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openHandbook(page)

  // The Conversation tab does not hold the diff, so a suggested change shows as code in the language of the file.
  const range = conversationThread(page, 'Read the notes and upload them in one step')
  const rangeBox = range.getByTestId('suggested-change')
  await expect(rangeBox).toContainText('Suggested change')
  await expect(rangeBox.getByTestId('suggested-change-code')).toHaveAttribute('data-language', 'typescript')
  await expect(rangeBox.locator('.hljs-keyword').first()).toHaveText('await')
  await expect(range).not.toContainText('```suggestion')

  // Several suggested changes in one comment stand in boxes of their own, between the text of the comment.
  const several = conversationThread(page, 'Either keep the old message')
  await expect(several.getByTestId('suggested-change')).toHaveCount(2)
  await expect(several).toContainText('or name the version')

  // A fence that is not closed stays a code block of the comment.
  const unclosed = conversationThread(page, 'push the tags of earlier releases')
  await expect(unclosed.getByTestId('suggested-change')).toHaveCount(0)
  await expect(unclosed.locator('pre code')).toContainText("await run('git', ['push', 'origin', tag])")

  // The fix of ProPR on a line of the Markdown file stands in a box without the markers of ProPR.
  const finding = conversationThread(page, 'The list names no owner for the notes')
  await expect(finding.getByTestId('suggested-change-code')).toHaveText('4. The writer publishes the notes.')
  await expect(page.getByTestId('pr-panel-conversation')).not.toContainText('propr-suggested-fix')
  await screenshots(page, range, 'diff-rendering-suggestion-conversation')

  // In the Changes tab, the box shows the change as a diff against the commented lines of the shown diff.
  const changes = await openChanges(page)
  const script = section(changes, 'scripts/publish.ts')
  const inline = script.getByTestId('inline-thread').filter({ hasText: 'Read the notes and upload them in one step' })
  const rows = inline.getByTestId('suggested-change-row')
  await expect(rows).toHaveCount(3)
  await expect(rows.nth(0)).toHaveAttribute('data-kind', 'removed')
  await expect(rows.nth(0)).toContainText('const notes = await readNotes(version)')
  await expect(rows.nth(1)).toHaveAttribute('data-kind', 'removed')
  await expect(rows.nth(2)).toHaveAttribute('data-kind', 'added')
  await expect(rows.nth(2)).toContainText('await upload(await readNotes(version))')
  await expect(rows.nth(2).locator('ins').first()).toBeVisible()
  await expect(rows.nth(2).locator('.hljs-keyword').first()).toHaveText('await')
  await expect(inline.getByTestId('suggested-change-code')).toHaveCount(0)

  const severalInline = script.getByTestId('inline-thread').filter({ hasText: 'Either keep the old message' })
  await expect(severalInline.getByTestId('suggested-change-diff')).toHaveCount(2)
  await expect(severalInline.getByTestId('suggested-change').nth(1).locator('[data-kind="added"]')).toContainText('Published ${version}')

  await expectNoHorizontalPageScroll(page)
  await screenshots(page, inline, 'diff-rendering-suggestion-inline')

  // The rendered Markdown has no lines, so the threads of the Markdown file stand below it, with the same diff box.
  const releasing = section(changes, 'docs/releasing.md')
  await expect(releasing).toContainText('Comments on this file')
  const markdownFinding = releasing.getByTestId('retained-thread').filter({ hasText: 'The list names no owner for the notes' })
  await expect(markdownFinding.locator('[data-kind="removed"]')).toContainText('4. Publish the notes.')
  await expect(markdownFinding.locator('[data-kind="added"]')).toContainText('4. The writer publishes the notes.')
  expect(pageErrors).toEqual([])
})

test('opens the source diff of a Markdown file at the line of a thread from the conversation', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openHandbook(page)

  await conversationThread(page, 'The list names no owner for the notes').getByTestId('thread-location').click()
  const changes = page.getByTestId('pr-panel-changes')
  const releasing = section(changes, 'docs/releasing.md')
  await expect(releasing.getByTestId('markdown-view-source')).toHaveAttribute('aria-pressed', 'true')
  const inline = releasing.getByTestId('inline-thread').filter({ hasText: 'The list names no owner for the notes' })
  await expect(inline).toBeInViewport()
  await expect(inline.locator('[data-kind="added"]')).toContainText('4. The writer publishes the notes.')
  expect(pageErrors).toEqual([])
})

test('renders the changed code of a part that starts or ends inside a code block as code', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openHandbook(page)
  const changes = await openChanges(page)

  // The first part holds the opening fence of the block and not its closing fence; the second part holds the closing
  // fence and not the opening fence. Both show the commands as code with the changed words marked.
  const setup = section(changes, 'docs/setup.md')
  const rendered = setup.getByTestId('markdown-diff')
  await expect(rendered.getByTestId('markdown-diff-lines')).toHaveText(['Lines 9–15', 'Lines 25–31'])
  const [start, end] = [rendered.getByTestId('markdown-diff-body').nth(0), rendered.getByTestId('markdown-diff-body').nth(1)]
  await expect(start.locator('h2')).toHaveText('Install the tools')
  await expect(start.locator('pre code ins')).toHaveText('@acme/')
  await expect(start.locator('pre code')).toContainText('handbook init\nhandbook check\nhandbook build')
  await expect(start.locator('h1, h3, ul, ol, p')).toHaveCount(0)
  await expect(end.locator('pre')).toHaveCount(1)
  await expect(end.locator('pre code ins')).toContainText('--dry-run')
  await expect(end.locator('pre code')).toContainText('handbook archive\nhandbook sitemap')
  await expect(end.locator('p')).toHaveCount(0)

  await screenshots(page, setup, 'diff-rendering-code-block-start')
  expect(pageErrors).toEqual([])
})

test('scrolls to the heading of an entry of the table of contents in an added Markdown file', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await openHandbook(page)
  const changes = await openChanges(page)

  const contributing = section(changes, 'docs/contributing.md')
  const body = contributing.getByTestId('markdown-diff-body')
  const entry = body.getByRole('link', { name: 'Publishing' })
  await expect(entry).toHaveAttribute('href', '#user-content-publishing')
  const heading = body.locator('h2#user-content-publishing')
  await expect(heading).toHaveText('Publishing')

  await screenshots(page, contributing, 'diff-rendering-toc-link')

  // The window is low enough that the heading lies below it while the table of contents is at its top.
  await page.setViewportSize({ width: 1600, height: 700 })
  await body.locator('h2#user-content-contents').evaluate((element) => element.scrollIntoView({ block: 'start' }))
  await expect(heading).not.toBeInViewport()
  const address = page.url()

  await entry.click()

  await expect(heading).toBeInViewport()
  expect(page.url()).toBe(address)
  // The heading stands below the sticky header of the file, which stays at the top of the list of files.
  const header = await contributing.getByTestId('browser-diff-section-header').boundingBox()
  const target = await heading.boundingBox()
  expect(target!.y).toBeGreaterThanOrEqual(header!.y + header!.height)
  await page.screenshot({ path: `${SCREENSHOTS}/diff-rendering-toc-link-target-1600.png` })
  expect(pageErrors).toEqual([])
})

// Screenshots of the page with the start of the target in view, at two widths. A target that fits into the window, such
// as a thread, is also taken alone. The page does not scroll sideways at either width.
async function screenshots(page: Page, target: Locator, name: string) {
  for (const [width, height] of [[1600, 1000], [1280, 900]] as const) {
    await page.setViewportSize({ width, height })
    await target.evaluate((element) => element.scrollIntoView({ block: 'start' }))
    await expectNoHorizontalPageScroll(page)
    await page.screenshot({ path: `${SCREENSHOTS}/${name}-${width}.png` })
  }
  await page.setViewportSize({ width: 1600, height: 1000 })
  const box = await target.boundingBox()
  if (box && box.height < 900) await target.screenshot({ path: `${SCREENSHOTS}/${name}-element.png` })
}
