<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <div ref="scroll" class="chat-messages" data-testid="chat-messages" @scroll="onScroll">
    <article v-for="turn in turns" :key="turn.id" class="chat-turn" data-testid="chat-turn">
      <p v-if="setupLabel(turn)" class="chat-turn-setup" data-testid="chat-turn-setup">{{ setupLabel(turn) }}</p>
      <p class="chat-question" data-testid="chat-question">{{ turn.question }}</p>

      <details v-if="turn.steps.length > 0" class="chat-steps" data-testid="chat-steps">
        <summary>
          <i class="fi fi-rr-angle-small-right chat-steps-mark" aria-hidden="true"></i>
          <span>{{ stepsLabel(turn) }}</span>
        </summary>
        <ul>
          <li v-for="step in turn.steps" :key="step.id" class="chat-step" :class="`chat-step--${step.kind}`" data-testid="chat-step">
            <template v-if="step.kind === 'tool'">
              <i class="fi" :class="stepIcon(step)" :title="stepState(step)" aria-hidden="true"></i>
              <span>{{ step.text }}<span v-if="step.outcome !== 'ok'" class="chat-step-state"> ({{ stepState(step) }})</span></span>
            </template>
            <span v-else class="chat-step-note">{{ step.text }}</span>
          </li>
        </ul>
      </details>
      <!-- eslint-disable-next-line vue/no-v-html -->
      <div
        v-if="turn.answer?.text && turn.answer.status !== 'failed'"
        class="chat-answer markdown-content"
        data-testid="chat-answer"
        v-html="renderChatMarkdown(turn.answer.text)"
      ></div>
      <ChatCommentCard
        v-for="prepared in commentsOf(turn)"
        :key="prepared.id"
        :client-id="clientId"
        :conversation-id="conversationId"
        :message-id="prepared.id"
        :comment="prepared.comment"
        @changed="emit('commentChanged', prepared.id, $event)"
        @stale="emit('commentsStale')"
      />
      <p v-if="progress(turn)" class="chat-progress" role="status" data-testid="chat-progress">
        <ProgressOrb />
        <span>{{ progress(turn) }}</span>
      </p>
      <p v-if="turn.answer?.status === 'failed'" class="chat-failed" data-testid="chat-failed">
        <i class="fi fi-rr-triangle-warning" aria-hidden="true"></i>
        <span>{{ endNotes[turn.id] ?? failureText(turn.answer.errorCode) }}</span>
      </p>
      <p v-if="turn.answer?.status === 'stopped'" class="chat-note" data-testid="chat-stopped">Stopped</p>
      <p v-if="endNotes[turn.id] && turn.answer?.status !== 'failed'" class="chat-note" data-testid="chat-end-note">{{ endNotes[turn.id] }}</p>
    </article>

    <p v-for="notice in notices" :key="notice" class="chat-notice" role="status" data-testid="chat-notice">
      <i class="fi fi-rr-info" aria-hidden="true"></i>
      <span>{{ notice }}</span>
    </p>
  </div>
</template>

<script setup lang="ts">
import { nextTick, ref, watch } from 'vue'
import ProgressOrb from '@/components/ProgressOrb.vue'
import { renderChatMarkdown } from '@/features/chat/chatMarkdown'
import ChatCommentCard from '@/features/chat/components/ChatCommentCard.vue'
import { failureText, type ChatStep, type ChatTurnView } from '@/features/chat/chatTurns'
import type { ChatPreparedComment, ChatPreparedCommentState } from '@/services/chatService'

const props = defineProps<{
  turns: ChatTurnView[]
  clientId: string
  /** The shown conversation, which holds the prepared comments. */
  conversationId: string
  /** What the end of a turn added to its answer, or why the answer is missing, by turn. */
  endNotes: Record<string, string>
  /** The conditions that ProPR reported for the running turn. */
  notices: string[]
  /** Whether the running turn waits for a free slot. */
  waiting: boolean
}>()

const emit = defineEmits<{
  commentChanged: [messageId: string, state: ChatPreparedCommentState]
  /** Another tab or the PR view decided about a comment. */
  commentsStale: []
}>()

const scroll = ref<HTMLElement | null>(null)
let atEnd = true

// The list follows the text of a running answer until the user scrolls up, and again after the user returns to the end.
function onScroll(): void {
  const element = scroll.value
  if (element) atEnd = element.scrollHeight - element.scrollTop - element.clientHeight < 48
}

function scrollToEnd(): void {
  void nextTick(() => {
    if (scroll.value) scroll.value.scrollTop = scroll.value.scrollHeight
  })
}

watch(() => props.turns.at(-1)?.id, () => {
  atEnd = true
  scrollToEnd()
}, { immediate: true })
watch(() => [props.turns, props.notices], () => {
  if (atEnd) scrollToEnd()
})

function commentsOf(turn: ChatTurnView): { id: string; comment: ChatPreparedComment }[] {
  return turn.steps.flatMap(step => (step.comment ? [{ id: step.id, comment: step.comment }] : []))
}

function setupLabel({ setup }: ChatTurnView): string {
  return [setup.agent && `Agent ${setup.agent}`, setup.skill && `Skill ${setup.skill}`].filter(Boolean).join(' · ')
}

function stepsLabel(turn: ChatTurnView): string {
  const calls = turn.steps.filter(step => step.kind === 'tool')
  const open = calls.findLast(step => step.outcome === null)
  if (open) return open.text
  return calls.length === 1 ? '1 step' : `${calls.length} steps`
}

function stepIcon(step: ChatStep): string {
  if (step.outcome === null) return 'fi-rr-hourglass-end'
  return step.outcome === 'ok' ? 'fi-rr-check' : 'fi-rr-cross-small'
}

function stepState(step: ChatStep): string {
  if (step.outcome === null) return 'running'
  return step.outcome === 'ok' ? 'done' : step.outcome
}

function progress(turn: ChatTurnView): string {
  const status = turn.answer?.status
  if (status === 'queued') return props.waiting ? 'Waiting for a free slot.' : 'Sending the message…'
  if (status !== 'running' || turn.answer?.text) return ''
  return turn.steps.length > 0 ? 'Reading…' : 'Thinking…'
}
</script>

<style scoped>
.chat-messages {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 0.75rem 1rem;
}

.chat-turn {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin-bottom: 1.25rem;
}

.chat-turn-setup {
  align-self: flex-end;
  max-width: 90%;
  margin: 0 0 -0.25rem;
  font-size: 0.75rem;
  color: var(--color-text-muted);
  overflow-wrap: anywhere;
}

.chat-question {
  align-self: flex-end;
  max-width: 90%;
  margin: 0;
  padding: 0.5rem 0.75rem;
  border-radius: var(--radius-lg);
  background: var(--color-surface-raised);
  font-size: 0.88rem;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.chat-steps {
  font-size: 0.8rem;
  color: var(--color-text-muted);
}

.chat-steps summary {
  display: flex;
  align-items: center;
  gap: 0.25rem;
  cursor: pointer;
  list-style: none;
}

.chat-steps summary::-webkit-details-marker {
  display: none;
}

.chat-steps[open] .chat-steps-mark {
  transform: rotate(90deg);
}

.chat-steps ul {
  margin: 0.35rem 0 0;
  padding: 0 0 0 1.1rem;
  list-style: none;
}

.chat-step {
  display: flex;
  align-items: baseline;
  gap: 0.4rem;
  padding: 0.12rem 0;
  overflow-wrap: anywhere;
}

.chat-step > .fi {
  flex: 0 0 auto;
  font-size: 0.7rem;
}

.chat-step-note {
  white-space: pre-wrap;
}

.chat-step-state {
  color: var(--color-warning);
}

.chat-answer {
  font-size: 0.88rem;
  line-height: 1.55;
  overflow-wrap: anywhere;
}

.chat-answer :deep(> :first-child) {
  margin-top: 0;
}

.chat-answer :deep(> :last-child) {
  margin-bottom: 0;
}

.chat-answer :deep(a[href]) {
  color: var(--color-accent);
}

.chat-answer :deep(pre) {
  max-width: 100%;
  padding: 0.6rem 0.75rem;
  overflow-x: auto;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-sm);
  background: var(--color-bg);
  font-size: 0.8rem;
}

.chat-answer :deep(table) {
  display: block;
  max-width: 100%;
  overflow-x: auto;
  border-collapse: collapse;
}

.chat-answer :deep(th),
.chat-answer :deep(td) {
  padding: 0.25rem 0.5rem;
  border: 1px solid var(--color-border);
  text-align: left;
}

.chat-progress,
.chat-failed,
.chat-notice {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  margin: 0;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.chat-failed {
  align-items: baseline;
  color: var(--color-danger);
}

.chat-notice {
  align-items: baseline;
  margin-bottom: 0.5rem;
}

.chat-note {
  margin: 0;
  font-size: 0.78rem;
  color: var(--color-text-muted);
}
</style>
