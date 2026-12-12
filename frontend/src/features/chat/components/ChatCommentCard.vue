<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <article class="chat-comment" :data-state="comment.state" data-testid="chat-comment" :aria-label="`Prepared comment: ${place}`">
    <header class="chat-comment-head">
      <span class="chat-comment-badge" data-testid="chat-comment-state">{{ STATES[comment.state] }}</span>
      <span class="chat-comment-place" data-testid="chat-comment-place">{{ place }}</span>
      <RouterLink class="chat-comment-target" :to="target" data-testid="chat-comment-target">
        #{{ comment.pullRequest.number }} in {{ comment.repositoryPath }}
      </RouterLink>
    </header>

    <p v-if="comment.threadText" class="chat-comment-thread" data-testid="chat-comment-thread">Thread: {{ comment.threadText }}</p>

    <template v-if="comment.state === 'open'">
      <p v-if="comment.kind === 'status'" class="chat-comment-status" data-testid="chat-comment-body">
        Changes the status of the thread to <strong>{{ threadStatusLabel(comment.status ?? '') }}</strong>.
      </p>
      <textarea
        v-else-if="editing"
        ref="box"
        v-model="text"
        class="chat-comment-text"
        rows="5"
        :maxlength="COMMENT_TEXT_LIMIT - lineCommentBody('', quote).length"
        :disabled="running !== null"
        aria-label="Text of the comment"
        data-testid="chat-comment-text"
        @keydown.esc.stop.prevent="cancelEdit"
      ></textarea>
      <!-- eslint-disable-next-line vue/no-v-html -->
      <div v-else class="chat-comment-body markdown-content" data-testid="chat-comment-body" v-html="renderChatMarkdown(lineCommentBody(text, quote))"></div>
      <template v-if="editing && quote">
        <p class="chat-comment-thread">ProPR adds the lines as a quote:</p>
        <!-- eslint-disable-next-line vue/no-v-html -->
        <div class="chat-comment-body markdown-content" data-testid="chat-comment-quote" v-html="renderChatMarkdown(lineCommentBody('', quote))"></div>
      </template>

      <p v-if="message" class="chat-comment-message" role="alert" data-testid="chat-comment-message">{{ message }}</p>

      <div class="chat-comment-actions">
        <button type="button" class="chat-comment-action" :disabled="blocked" data-testid="chat-comment-post" @click="post">
          {{ running === 'post' ? 'Posting…' : 'Post now' }}
        </button>
        <button type="button" class="chat-comment-action" :disabled="blocked" data-testid="chat-comment-review" @click="addToReview">
          {{ running === 'review' ? 'Adding…' : 'Add to review' }}
        </button>
        <button v-if="replaceable" type="button" class="chat-comment-action" :disabled="blocked" data-testid="chat-comment-general" @click="makeGeneral">
          Make it a general comment
        </button>
        <template v-if="comment.kind !== 'status'">
          <button v-if="editing" type="button" class="chat-comment-action" :disabled="running !== null" data-testid="chat-comment-cancel" @click="cancelEdit">Undo my changes</button>
          <button v-else type="button" class="chat-comment-action" :disabled="blocked" data-testid="chat-comment-edit" @click="edit">Edit</button>
          <button type="button" class="chat-comment-action" data-testid="chat-comment-copy" @click="copy">{{ copied ? 'Copied' : 'Copy' }}</button>
        </template>
        <button type="button" class="chat-comment-action" :disabled="running !== null" data-testid="chat-comment-discard" @click="discard">Discard</button>
      </div>
    </template>

    <template v-else>
      <p v-if="message" class="chat-comment-message" role="alert" data-testid="chat-comment-message">{{ message }}</p>
      <details v-if="comment.text" class="chat-comment-original">
        <summary>Text that the chat prepared</summary>
        <!-- eslint-disable-next-line vue/no-v-html -->
        <div class="chat-comment-body markdown-content" v-html="renderChatMarkdown(comment.text)"></div>
      </details>
    </template>
  </article>
</template>

<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { renderChatMarkdown } from '@/features/chat/chatMarkdown'
import { reportChatCommentWrite } from '@/features/chat/chatPullRequestContext'
import { COMMENT_TEXT_LIMIT, lineCommentBody } from '@/features/pull-requests/pullRequestCommentRules'
import { draftPlace, LINE_REFUSALS } from '@/features/pull-requests/pullRequestReviewRules'
import type { PostedDraft } from '@/features/pull-requests/usePullRequestReviewDrafts'
import { pullRequestViewRoute } from '@/features/pull-requests/pullRequestViewRoute'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'
import { discardChatComment, type ChatPreparedComment, type ChatPreparedCommentState } from '@/services/chatService'
import { addPullRequestReviewDraft, postPullRequestReviewDraft, type PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

const props = defineProps<{
  clientId: string
  conversationId: string
  /** The tool message that holds the comment. The draft in the review gets the same identifier. */
  messageId: string
  comment: ChatPreparedComment
}>()

const emit = defineEmits<{
  changed: [state: ChatPreparedCommentState]
  /** Another tab or the PR view decided about the comment. */
  stale: []
}>()

const STATES: Record<ChatPreparedCommentState, string> = {
  open: 'Not posted',
  inReview: 'In your review',
  posted: 'Posted',
  discarded: 'Discarded',
}

const text = ref(props.comment.text ?? '')
const editing = ref(false)
/** Whether the user made a comment on lines a general comment, for example after a push changed its lines. */
const general = ref(false)
const running = ref<'post' | 'review' | 'discard' | null>(null)
const message = ref('')
const refusalCode = ref('')
const copied = ref(false)
const box = ref<HTMLTextAreaElement | null>(null)

const identity = computed(() => {
  const { provider, hostBaseUrl, repositoryId, number } = props.comment.pullRequest
  return { provider, host: hostBaseUrl, repository: repositoryId, number }
})
const kind = computed(() => (general.value ? 'comment' : props.comment.kind))
/** The lines that ProPR adds to the text on a host without comments on several lines. */
const quote = computed(() => (kind.value === 'line' ? props.comment.anchor?.quote ?? null : null))
const place = computed(() => draftPlace({ kind: kind.value, anchor: props.comment.anchor }))
const target = computed(() => pullRequestViewRoute(identity.value, {
  clientId: props.clientId,
  tab: kind.value === 'line' ? 'changes' : 'conversation',
  from: 'pull-requests',
}))
const blocked = computed(() => running.value !== null || (props.comment.kind !== 'status' && !text.value.trim()))
const replaceable = computed(() => kind.value === 'line' && LINE_REFUSALS.has(refusalCode.value))

function edit(): void {
  editing.value = true
  void nextTick(() => box.value?.focus())
}

function cancelEdit(): void {
  text.value = props.comment.text ?? ''
  editing.value = false
}

function makeGeneral(): void {
  general.value = true
  message.value = ''
  refusalCode.value = ''
}

async function copy(): Promise<void> {
  try {
    await navigator.clipboard.writeText(text.value)
    copied.value = true
    setTimeout(() => { copied.value = false }, 2_000)
  } catch {
    message.value = 'The browser did not allow ProPR to copy the text.'
  }
}

// Runs one request. A failure leaves the comment as it is and states the reason.
async function run(action: 'post' | 'review' | 'discard', send: () => Promise<void>, fallback: string): Promise<void> {
  if (running.value) return
  running.value = action
  message.value = ''
  refusalCode.value = ''
  try {
    await send()
  } catch (error) {
    message.value = error instanceof Error && error.message ? error.message : fallback
  } finally {
    running.value = null
  }
}

// Puts the comment into the review of the user. Returns null when ProPR refused it.
async function add(): Promise<PullRequestReviewDraft | null> {
  const { threadKey, status, anchor } = props.comment
  const added = await addPullRequestReviewDraft(props.clientId, identity.value, {
    chatMessageId: props.messageId,
    ...(kind.value === 'status' ? { status, threadKey } : { text: text.value }),
    ...(kind.value === 'reply' && { threadKey }),
    ...(kind.value === 'line' && anchor && { anchor }),
  })
  if (!('written' in added)) return added
  message.value = added.message
  refusalCode.value = added.code
  if (added.code === 'draft_unavailable') emit('stale')
  return null
}

function report(posted: PostedDraft | null): void {
  reportChatCommentWrite({ clientId: props.clientId, pullRequest: props.comment.pullRequest, posted })
}

const addToReview = () => run('review', async () => {
  if (!await add()) return
  emit('changed', 'inReview')
  report(null)
}, 'The comment could not be added to your review.')

// The comment passes through the review, so a comment that the provider refuses stays there. Without an answer, only a new
// read shows whether ProPR posted the comment.
const post = () => run('post', async () => {
  const draft = await add()
  if (!draft) return
  let posted: PostedDraft | null = null
  try {
    const result = await postPullRequestReviewDraft(props.clientId, identity.value, props.messageId)
    if (result.written) posted = { draft, written: result }
    else message.value = result.code === 'write_unconfirmed' ? result.message : `${result.message} The comment is in your review of the pull request.`
  } finally {
    emit('changed', posted ? 'posted' : 'inReview')
    if (!posted) emit('stale')
    report(posted)
  }
}, 'The comment could not be posted. It is in your review of the pull request.')

const discard = () => run('discard', async () => {
  emit('changed', await discardChatComment(props.clientId, props.conversationId, props.messageId))
}, 'The comment could not be discarded.')
</script>

<style scoped>
.chat-comment {
  display: flex;
  flex-direction: column;
  gap: 0.45rem;
  padding: 0.65rem 0.75rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  background: var(--color-surface);
}

.chat-comment[data-state='open'] {
  border-style: dashed;
}

.chat-comment-head {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.25rem 0.5rem;
  font-size: 0.78rem;
}

.chat-comment-badge {
  padding: 0.05rem 0.45rem;
  border-radius: var(--radius-xs);
  background: var(--color-accent-soft);
  color: var(--color-text);
  font-size: 0.72rem;
  font-weight: 600;
}

.chat-comment[data-state='discarded'] .chat-comment-badge {
  background: var(--color-surface-raised);
  color: var(--color-text-muted);
}

.chat-comment-place {
  color: var(--color-text-muted);
  overflow-wrap: anywhere;
}

.chat-comment-target {
  color: var(--color-accent);
  overflow-wrap: anywhere;
}

.chat-comment-thread {
  margin: 0;
  font-size: 0.8rem;
  color: var(--color-text-muted);
  overflow-wrap: anywhere;
}

.chat-comment-body,
.chat-comment-status {
  margin: 0;
  font-size: 0.85rem;
  line-height: 1.5;
  overflow-wrap: anywhere;
}

.chat-comment-body :deep(> :first-child) {
  margin-top: 0;
}

.chat-comment-body :deep(> :last-child) {
  margin-bottom: 0;
}

.chat-comment-body :deep(pre) {
  max-width: 100%;
  overflow-x: auto;
}

.chat-comment-text {
  width: 100%;
  resize: vertical;
  font-size: 0.85rem;
  line-height: 1.5;
}

.chat-comment-message {
  margin: 0;
  font-size: 0.8rem;
  color: var(--color-warning);
}

.chat-comment-original {
  font-size: 0.8rem;
  color: var(--color-text-muted);
}

.chat-comment-original summary {
  cursor: pointer;
}

.chat-comment-original .chat-comment-body {
  margin-top: 0.4rem;
}

.chat-comment-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 0.35rem 0.9rem;
}

.chat-comment-action {
  padding: 0;
  border: 0;
  background: none;
  color: var(--color-accent);
  font: inherit;
  font-size: 0.78rem;
  cursor: pointer;
}

.chat-comment-action:hover:not(:disabled) {
  text-decoration: underline;
}

.chat-comment-action:disabled {
  cursor: not-allowed;
  opacity: 0.6;
}
</style>
