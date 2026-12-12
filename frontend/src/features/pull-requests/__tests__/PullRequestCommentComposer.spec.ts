// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'

const mounted: VueWrapper[] = []

function mountComposer(props: Record<string, unknown> = {}): VueWrapper {
  const wrapper = mount(PullRequestCommentComposer, {
    props: { modelValue: 'Looks good.', label: 'New comment', submitLabel: 'Post comment', ...props },
    attachTo: document.body,
    global: { stubs: { RouterLink: { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' } } },
  })
  mounted.push(wrapper)
  return wrapper
}

const submitButton = (wrapper: VueWrapper) => wrapper.get('[data-testid="comment-composer-submit"]')

describe('PullRequestCommentComposer', () => {
  afterEach(() => {
    mounted.splice(0).forEach((wrapper) => wrapper.unmount())
  })

  it('takes the focus when it opens and counts the characters up to 8,000', () => {
    const wrapper = mountComposer()

    expect(document.activeElement).toBe(wrapper.get('[data-testid="comment-composer-text"]').element)
    expect(wrapper.get('[data-testid="comment-composer-count"]').text()).toBe('11 / 8,000')
    expect(submitButton(wrapper).attributes('disabled')).toBeUndefined()
  })

  it('disables Post for a blank text and for a text above the limit', async () => {
    const wrapper = mountComposer({ modelValue: '   \n' })
    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()

    await wrapper.setProps({ modelValue: 'x'.repeat(8_001) })
    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="comment-composer-count"]').text()).toBe('8,001 / 8,000')
    expect(wrapper.get('[data-testid="comment-composer-too-long"]').text()).toBe('The text is longer than 8,000 characters.')
    expect(wrapper.get('[data-testid="comment-composer-text"]').attributes('aria-invalid')).toBe('true')
  })

  it('emits the typed text', async () => {
    const wrapper = mountComposer({ modelValue: '' })

    await wrapper.get('[data-testid="comment-composer-text"]').setValue('New text')

    expect(wrapper.emitted('update:modelValue')).toEqual([['New text']])
  })

  it('posts with the main button and Ctrl+Enter while no review is active, and offers to start one', async () => {
    const wrapper = mountComposer({ review: { active: false, saving: false } })
    const review = wrapper.get('[data-testid="comment-composer-review"]')

    expect(review.text()).toBe('Start a review')
    expect(submitButton(wrapper).text()).toBe('Post comment')
    await wrapper.get('[data-testid="comment-composer-text"]').trigger('keydown', { key: 'Enter', ctrlKey: true })
    expect(wrapper.emitted('submit')).toHaveLength(1)
    expect(wrapper.emitted('review')).toBeUndefined()
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('submit')).toHaveLength(2)
    await review.trigger('click')
    expect(wrapper.emitted('review')).toHaveLength(1)
  })

  it('adds to an active review with Ctrl+Enter and posts at once only with Post now', async () => {
    const wrapper = mountComposer({ review: { active: true, saving: false } })

    expect(wrapper.get('[data-testid="comment-composer-review"]').text()).toBe('Add to review')
    expect(submitButton(wrapper).text()).toBe('Post now')
    await wrapper.get('[data-testid="comment-composer-text"]').trigger('keydown', { key: 'Enter', ctrlKey: true })
    expect(wrapper.emitted('review')).toHaveLength(1)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('review')).toHaveLength(2)
    expect(wrapper.emitted('submit')).toBeUndefined()
    await submitButton(wrapper).trigger('click')
    expect(wrapper.emitted('submit')).toHaveLength(1)
  })

  it('posts with Ctrl+Enter and Cmd+Enter and cancels with Escape', async () => {
    const wrapper = mountComposer()
    const text = wrapper.get('[data-testid="comment-composer-text"]')

    await text.trigger('keydown', { key: 'Enter', ctrlKey: true })
    await text.trigger('keydown', { key: 'Enter', metaKey: true })
    await text.trigger('keydown', { key: 'Enter' })
    await text.trigger('keydown', { key: 'Escape' })

    expect(wrapper.emitted('submit')).toHaveLength(2)
    expect(wrapper.emitted('cancel')).toHaveLength(1)
  })

  it('ignores Enter and Escape while an input method composes text', async () => {
    const wrapper = mountComposer()
    const text = wrapper.get('[data-testid="comment-composer-text"]')

    await text.trigger('keydown', { key: 'Escape', isComposing: true })
    await text.trigger('keydown', { key: 'Enter', ctrlKey: true, isComposing: true })

    expect(wrapper.emitted('cancel')).toBeUndefined()
    expect(wrapper.emitted('submit')).toBeUndefined()
  })

  it('keeps the text read-only while it posts and does not post or cancel twice', async () => {
    const wrapper = mountComposer({ busy: true })
    const text = wrapper.get('[data-testid="comment-composer-text"]')

    await text.trigger('keydown', { key: 'Enter', ctrlKey: true })
    await text.trigger('keydown', { key: 'Escape' })

    expect(text.attributes('readonly')).toBeDefined()
    expect(submitButton(wrapper).text()).toBe('Posting…')
    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="comment-composer-cancel"]').attributes('disabled')).toBeDefined()
    expect(wrapper.emitted('submit')).toBeUndefined()
    expect(wrapper.emitted('cancel')).toBeUndefined()
  })

  it('disables Post while another write runs and keeps the text editable', () => {
    const wrapper = mountComposer({ blocked: true })

    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="comment-composer-text"]').attributes('readonly')).toBeUndefined()
  })

  it('renders the Markdown in the preview without scripts', async () => {
    const wrapper = mountComposer({ modelValue: '**Bold** <img src="x" onerror="alert(1)"><script>alert(2)</script>' })

    await wrapper.get('[data-testid="comment-composer-preview-mode"]').trigger('click')

    const preview = wrapper.get('[data-testid="comment-composer-preview"]')
    expect(preview.find('strong').text()).toBe('Bold')
    expect(preview.html()).not.toContain('onerror')
    expect(preview.html()).not.toContain('<script')
    expect(wrapper.get('[data-testid="comment-composer-text"]').isVisible()).toBe(false)
  })

  it('opens the links of the preview in a new tab', async () => {
    const wrapper = mountComposer({ modelValue: 'See [the ticket](https://tracker.example/3) and [the notes](#notes).' })

    await wrapper.get('[data-testid="comment-composer-preview-mode"]').trigger('click')

    const [ticket, notes] = wrapper.get('[data-testid="comment-composer-preview"]').findAll('a')
    expect(ticket!.attributes('target')).toBe('_blank')
    expect(ticket!.attributes('rel')).toBe('noopener noreferrer')
    expect(notes!.attributes('target')).toBeUndefined()
  })

  it('shows the note above the text and a refusal with the link to the source control accounts', () => {
    const wrapper = mountComposer({
      note: 'GitHub has no replies to this comment. ProPR posts your reply as a new comment that quotes it.',
      notice: { code: 'same_account_as_connection', message: 'Your token belongs to the account of the connection.', tone: 'error', settingsLink: true },
    })

    expect(wrapper.get('[data-testid="comment-composer-note"]').text()).toContain('GitHub has no replies to this comment.')
    const notice = wrapper.get('[data-testid="comment-composer-notice"]')
    expect(notice.text()).toContain('Your token belongs to the account of the connection.')
    const link = notice.get('[data-testid="comment-settings-link"]')
    expect(JSON.parse(link.attributes('data-to')!)).toEqual({ path: '/settings', query: { tab: 'scm-accounts' } })
    // The settings open in a new browser tab, so the draft stays in this one.
    expect(link.attributes('target')).toBe('_blank')
  })
})
