// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { reactive } from 'vue'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import RetainedFileList from '@/features/reviews/components/RetainedFileList.vue'
import type { RetainedFile } from '@/features/reviews/composables/useRetainedPrData'

const files: RetainedFile[] = [
  { filePath: 'src/auth/tokens.ts', changeType: 'Modified', isBinary: false },
  { filePath: 'assets/logo.png', changeType: 'Added', isBinary: true },
  { filePath: 'README.md', changeType: 'Modified', isBinary: false },
]

function mountList(props: Partial<InstanceType<typeof RetainedFileList>['$props']> = {}) {
  return mount(RetainedFileList, {
    props: {
      files,
      commentCount: (filePath: string) => (filePath === 'src/auth/tokens.ts' ? 3 : 0),
      threadCount: (filePath: string) => (filePath === 'src/auth/tokens.ts' ? 1 : 0),
      ...props,
    },
  })
}

describe('RetainedFileList', () => {
  it('renders nested folders for the files\' directory paths', () => {
    const wrapper = mountList()

    const folderPaths = wrapper
      .findAll('[data-testid="retained-file-folder"]')
      .map(f => f.attributes('data-folder-path'))

    // `src/auth/tokens.ts` produces nested `src` and `src/auth` folders; `assets/logo.png`
    // produces an `assets` folder; the root-level `README.md` produces no folder.
    expect(folderPaths).toContain('src')
    expect(folderPaths).toContain('src/auth')
    expect(folderPaths).toContain('assets')
    expect(folderPaths).not.toContain('') // root is never a folder row
  })

  it('renders a file leaf showing its basename, change type, and (full path) data attribute', () => {
    const wrapper = mountList()

    const items = wrapper.findAll('[data-testid="retained-file-item"]')
    expect(items).toHaveLength(3)

    const tokensLeaf = wrapper.find('[data-file-path="src/auth/tokens.ts"]')
    expect(tokensLeaf.exists()).toBe(true)
    // Leaf text is the basename, not the full path, so long paths stay readable.
    expect(tokensLeaf.text()).toContain('tokens.ts')
    expect(wrapper.text()).not.toContain('src/auth/tokens.ts')
    // Full path is preserved as a hover title on the file name.
    expect(tokensLeaf.find('.retained-file-name').attributes('title')).toBe('src/auth/tokens.ts')

    const tokensKind = tokensLeaf.get('[data-testid="retained-file-change-type"]')
    expect(tokensKind.text()).toBe('M')
    expect(tokensKind.attributes('title')).toBe('Modified')
    expect(tokensKind.attributes('aria-label')).toBe('Modified')
    const logoKind = wrapper.get('[data-file-path="assets/logo.png"] [data-testid="retained-file-change-type"]')
    expect(logoKind.text()).toBe('A')
    expect(logoKind.attributes('title')).toBe('Added')
  })

  it('marks a binary file with an icon whose tooltip names it', () => {
    const wrapper = mountList()

    expect(wrapper.get('[data-file-path="assets/logo.png"] [data-testid="retained-file-binary"]').attributes('title')).toBe('Binary file')
    expect(wrapper.find('[data-file-path="README.md"] [data-testid="retained-file-binary"]').exists()).toBe(false)
  })

  it('shows a comment badge only on files that have retained comments', () => {
    const wrapper = mountList()

    const badges = wrapper.findAll('[data-testid="retained-file-comment-badge"]')
    expect(badges).toHaveLength(1)
    expect(badges[0].text()).toContain('3')
    expect(badges[0].attributes('title')).toBe('1 thread, 3 comments')
  })

  it('emits select with the file when a leaf is clicked', async () => {
    const wrapper = mountList()

    await wrapper.find('[data-file-path="src/auth/tokens.ts"]').trigger('click')

    const emitted = wrapper.emitted('select')
    expect(emitted).toBeTruthy()
    expect((emitted?.[0]?.[0] as RetainedFile).filePath).toBe('src/auth/tokens.ts')
  })

  it('reflects the selected file with the active highlight', () => {
    const wrapper = mountList({ selectedFilePath: 'src/auth/tokens.ts' })

    const tokensLeaf = wrapper.find('[data-file-path="src/auth/tokens.ts"]')
    expect(tokensLeaf.classes()).toContain('retained-file-item--active')

    const logoLeaf = wrapper.find('[data-file-path="assets/logo.png"]')
    expect(logoLeaf.classes()).not.toContain('retained-file-item--active')
  })

  it('collapses a folder when its toggle is clicked, hiding its descendant leaves', async () => {
    const wrapper = mountList()

    // Initially expanded: the leaf under src/auth is in the DOM.
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(true)

    await wrapper.get('button[aria-label="Collapse src"]').trigger('click')

    // Collapsing `src` removes its nested folder and the leaf beneath it.
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(false)
    const foldersAfter = wrapper
      .findAll('[data-testid="retained-file-folder"]')
      .map(f => f.attributes('data-folder-path'))
    expect(foldersAfter).toContain('src')
    expect(foldersAfter).not.toContain('src/auth')
    expect(wrapper.get('button[aria-label="Expand src"]').attributes('aria-expanded')).toBe('false')
  })

  it('emits select-folder when a folder name is clicked and expands the folder if it was collapsed', async () => {
    const wrapper = mountList()
    await wrapper.get('button[aria-label="Collapse src"]').trigger('click')

    await wrapper.get('[data-testid="retained-file-folder"][data-folder-path="src"]').trigger('click')

    expect(wrapper.emitted('select-folder')).toEqual([['src']])
    expect(wrapper.emitted('select')).toBeUndefined()
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(true)
  })

  it('marks the folder whose files the diff pane shows', () => {
    const wrapper = mountList({ selectedFolderPath: 'src/auth' })

    const selected = wrapper.get('[data-testid="retained-file-folder"][data-folder-path="src/auth"]')
    expect(selected.attributes('aria-pressed')).toBe('true')
    expect(wrapper.get('[data-testid="retained-file-folder"][data-folder-path="src"]').attributes('aria-pressed')).toBe('false')
  })

  it('renders an empty state when there are no retained files', () => {
    const wrapper = mountList({ files: [] })

    expect(wrapper.find('[data-testid="retained-file-list-empty"]').exists()).toBe(true)
    expect(wrapper.findAll('[data-testid="retained-file-item"]')).toHaveLength(0)
    expect(wrapper.findAll('[data-testid="retained-file-folder"]')).toHaveLength(0)
  })

  it('expands new filter results while allowing their folders to collapse', async () => {
    const wrapper = mountList()
    await wrapper.get('button[aria-label="Collapse src"]').trigger('click')
    await wrapper.setProps({ expandAll: true, files: [files[0]] })
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(true)
    await wrapper.get('button[aria-label="Collapse src"]').trigger('click')
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(false)
    expect(wrapper.find('[data-file-path="README.md"]').exists()).toBe(false)
    await wrapper.setProps({ files: [files[0], files[2]] })
    expect(wrapper.find('[data-file-path="README.md"]').exists()).toBe(true)
    expect(wrapper.find('[data-file-path="src/auth/tokens.ts"]').exists()).toBe(true)
  })
})

describe('RetainedFileList with reviewed marks', () => {
  const markedFiles: RetainedFile[] = [
    { filePath: 'src/auth/tokens.ts', changeType: 'Modified', isBinary: false },
    { filePath: 'src/auth/session.ts', changeType: 'Modified', isBinary: false },
    { filePath: 'src/cart.ts', changeType: 'Modified', isBinary: false },
    { filePath: 'README.md', changeType: 'Modified', isBinary: false },
  ]

  function mountMarked(reviewed: string[], options: { outdated?: string[]; canMark?: boolean } = {}) {
    const state = reactive({ reviewed: new Set(reviewed) })
    const marks: BrowserReviewMarks = {
      canMark: () => options.canMark ?? true,
      isReviewed: (path) => state.reviewed.has(path),
      isOutdated: (path) => (options.outdated ?? []).includes(path),
      toggle: vi.fn((paths: string[], value: boolean) => {
        paths.forEach((path) => (value ? state.reviewed.add(path) : state.reviewed.delete(path)))
      }),
    }
    const wrapper = mount(RetainedFileList, {
      props: { files: markedFiles, commentCount: () => 0, threadCount: () => 0, marks },
    })
    return { wrapper, marks }
  }

  function checkbox(wrapper: ReturnType<typeof mount>, path: string) {
    return wrapper.get(`[data-testid="review-mark-checkbox"][data-review-path="${path}"]`)
  }

  it('shows no checkboxes without marks', () => {
    const wrapper = mountList()

    expect(wrapper.find('[data-testid="review-mark-checkbox"]').exists()).toBe(false)
  })

  it('checks reviewed files and shows a folder with some reviewed files as mixed', () => {
    const { wrapper } = mountMarked(['src/auth/tokens.ts'])

    const tokens = checkbox(wrapper, 'src/auth/tokens.ts')
    const session = checkbox(wrapper, 'src/auth/session.ts')
    const auth = checkbox(wrapper, 'src/auth')
    expect((tokens.element as HTMLInputElement).checked).toBe(true)
    expect(tokens.attributes('aria-label')).toBe('Mark as unreviewed · src/auth/tokens.ts')
    expect((session.element as HTMLInputElement).checked).toBe(false)
    expect(session.attributes('aria-label')).toBe('Mark as reviewed · src/auth/session.ts')
    expect((auth.element as HTMLInputElement).indeterminate).toBe(true)
    expect(auth.attributes('aria-checked')).toBe('mixed')
    expect(auth.attributes('data-mixed')).toBe('')
    expect(auth.attributes('aria-label')).toBe('Mark as reviewed · src/auth')
    expect(checkbox(wrapper, 'src').attributes('aria-checked')).toBe('mixed')
    expect(wrapper.get('[data-file-path="src/auth/tokens.ts"]').classes()).toContain('retained-file-item--reviewed')
  })

  it('keeps the checkbox of a folder without reviewed files in the tree and quiet until it is needed', () => {
    const { wrapper } = mountMarked(['src/cart.ts'])

    expect(checkbox(wrapper, 'src/auth').classes()).toContain('retained-folder-mark--idle')
    expect(checkbox(wrapper, 'src').classes()).not.toContain('retained-folder-mark--idle')
    expect(checkbox(wrapper, 'README.md').classes()).not.toContain('retained-folder-mark--idle')
  })

  it('marks every file below a folder unless all of them are reviewed', async () => {
    const { wrapper, marks } = mountMarked(['src/auth/tokens.ts'])

    await checkbox(wrapper, 'src/auth').trigger('change')
    expect(marks.toggle).toHaveBeenLastCalledWith(['src/auth/tokens.ts', 'src/auth/session.ts'], true)
    const auth = checkbox(wrapper, 'src/auth')
    expect((auth.element as HTMLInputElement).checked).toBe(true)
    expect((auth.element as HTMLInputElement).indeterminate).toBe(false)
    expect(auth.attributes('aria-checked')).toBe('true')
    expect(auth.attributes('aria-label')).toBe('Mark as unreviewed · src/auth')

    await auth.trigger('change')
    expect(marks.toggle).toHaveBeenLastCalledWith(['src/auth/tokens.ts', 'src/auth/session.ts'], false)
    expect((checkbox(wrapper, 'src/auth').element as HTMLInputElement).checked).toBe(false)
    expect(checkbox(wrapper, 'src/auth').attributes('aria-checked')).toBe('false')
  })

  it('marks one file from its checkbox without selecting it', async () => {
    const { wrapper, marks } = mountMarked([])

    await checkbox(wrapper, 'README.md').trigger('click')
    await checkbox(wrapper, 'README.md').trigger('change')

    expect(marks.toggle).toHaveBeenCalledWith(['README.md'], true)
    expect(wrapper.emitted('select')).toBeUndefined()
  })

  it('shows the files that changed since the review of the user', () => {
    const { wrapper } = mountMarked([], { outdated: ['src/cart.ts'] })

    const outdated = wrapper.findAll('[data-testid="retained-file-outdated"]')
    expect(outdated).toHaveLength(1)
    expect(outdated[0]!.attributes('title')).toBe('Changed since your review')
    expect(wrapper.get('[data-file-path="src/cart.ts"]').find('[data-testid="retained-file-outdated"]').exists()).toBe(true)
  })

  it('disables the checkboxes while the user cannot mark files', () => {
    const { wrapper } = mountMarked([], { canMark: false })

    const boxes = wrapper.findAll('[data-testid="review-mark-checkbox"]')
    expect(boxes.length).toBeGreaterThan(0)
    expect(boxes.every((box) => box.attributes('disabled') !== undefined)).toBe(true)
  })
})
