<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
  <div id="app" :class="{ 'app-pr-workspace': isPrReview, 'app-compact-header': isPrReview || chatOffered }">
    <AppHeader v-if="isAuthenticated">
      <template #notifications>
        <button
          v-if="isPrReview && hasInstallationNotices"
          ref="noticesTrigger"
          type="button"
          class="installation-notices-trigger"
          :class="{ 'installation-notices-warning': authorOverageNotice !== null }"
          aria-label="Installation notices"
          title="Installation notices"
          :aria-expanded="noticesOpen"
          :aria-controls="noticesId"
          data-testid="installation-notices-trigger"
          @click="noticesOpen = !noticesOpen"
        >
          <i class="fi fi-rr-info" aria-hidden="true"></i>
        </button>
        <button
          v-if="chatOffered"
          ref="chatTrigger"
          type="button"
          class="chat-trigger"
          :aria-label="chat.finished.value ? 'Chat, an answer ended' : 'Chat'"
          title="Chat"
          :aria-expanded="chat.open.value"
          data-testid="chat-toggle"
          @click="chat.setOpen(!chat.open.value)"
        >
          <i class="fi fi-rr-comment-alt" aria-hidden="true"></i>
          <span>Chat</span>
          <i v-if="chat.finished.value" class="chat-trigger-mark" aria-hidden="true" data-testid="chat-finished-mark"></i>
        </button>
      </template>
    </AppHeader>
    <PlatformAdminElevationBanner v-if="isAuthenticated" />
    <div
      v-if="isAuthenticated"
      v-show="!isPrReview || noticesOpen"
      :id="noticesId"
      ref="noticesRegion"
      class="app-notices"
    >
      <AuthorOverageNotice />
      <UsageStatisticsNotice :presented="!isPrReview || noticesOpen" />
    </div>
    <div ref="content" :class="{ 'app-pr-content': isPrReview, 'app-content--narrow': narrowContent }" :style="contentStyle">
      <RouterView />
    </div>
    <ChatPanel v-if="chat.visible.value" :panel="chat" :content="content" :overlay="!wide" @close="closeChat" />
    <output v-if="chat.finished.value && !chat.finishedDismissed.value" class="chat-finished" data-testid="chat-finished">
      <span>{{ chat.finished.value.message }}</span>
      <button type="button" class="btn-secondary" data-testid="chat-finished-open" @click="openFinishedChat">Open</button>
      <button type="button" class="btn-ghost" title="Dismiss" aria-label="Dismiss" data-testid="chat-finished-dismiss" @click="chat.finishedDismissed.value = true">
        <i class="fi fi-rr-cross-small" aria-hidden="true"></i>
      </button>
    </output>
    <AppNotification />
    <footer v-if="isAuthenticated && !isPrReview" class="app-footer">
      Powered by <a href="https://meister-dev.ai" target="_blank" rel="noopener noreferrer" class="footer-link">meister-dev.ai</a>
    </footer>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, useId, watch } from 'vue'
import { RouterView, useRoute, useRouter } from 'vue-router'
import AppHeader from '@/components/navigation/AppHeader.vue'
import AppNotification from '@/components/feedback/AppNotification.vue'
import UsageStatisticsNotice from '@/features/usage-statistics/components/UsageStatisticsNotice.vue'
import AuthorOverageNotice from '@/features/licensing/components/AuthorOverageNotice.vue'
import PlatformAdminElevationBanner from '@/features/elevations/components/PlatformAdminElevationBanner.vue'
import { useSession } from '@/composables/useSession'
import { useLicensing } from '@/composables/useLicensing'
import { useUsageStatistics } from '@/composables/useUsageStatistics'
import { useChatOffered } from '@/features/chat/chatLicense'
import ChatPanel from '@/features/chat/components/ChatPanel.vue'
import { useChatPanel } from '@/features/chat/useChatPanel'

const { isAuthenticated, isAdmin } = useSession()
const { authorOverageNotice } = useLicensing()
const { settings, noticeRequired } = useUsageStatistics()
const route = useRoute()
const router = useRouter()
const isPrReview = computed(() => route.name === 'pull-request-view')
const hasInstallationNotices = computed(() => isAuthenticated.value && isAdmin.value && (
  authorOverageNotice.value !== null
  || (noticeRequired.value && settings.value?.communityOptIn !== false)
))
const noticesOpen = ref(false)
const noticesId = useId()
const noticesTrigger = ref<HTMLButtonElement | null>(null)
const noticesRegion = ref<HTMLElement | null>(null)

// The panel stands beside the content from this width of the window on and lies over it in a narrower window.
const CHAT_BESIDE_CONTENT = 1100
// With less width beside the panel, the sidebar of a page stands above its content.
const STACKED_SIDEBAR_BELOW = 1280
const chatLicensed = useChatOffered()
const chatOffered = computed(() => isAuthenticated.value && chatLicensed.value && route.meta.chatPanel === true)
const chat = useChatPanel(chatOffered)
const content = ref<HTMLElement | null>(null)
const chatTrigger = ref<HTMLButtonElement | null>(null)
const windowWidth = ref(window.innerWidth)
const wide = computed(() => windowWidth.value >= CHAT_BESIDE_CONTENT)
const beside = computed(() => chat.visible.value && wide.value)
const contentStyle = computed(() => (beside.value ? { paddingRight: `${chat.width.value}px` } : undefined))
// The media queries of the pages read the width of the window, so the class tells them that less than that is left.
const narrowContent = computed(() => beside.value && windowWidth.value - chat.width.value < STACKED_SIDEBAR_BELOW)
const onResize = (): void => { windowWidth.value = window.innerWidth }

function closeChat(): void {
  chat.setOpen(false)
  chatTrigger.value?.focus()
}

// The panel belongs to the pull request pages, and the PR view shows conversations of its own client only.
async function openFinishedChat(): Promise<void> {
  const context = chat.context.value
  if (!chatOffered.value || (context && context.clientId !== chat.finished.value?.clientId)) await router.push({ name: 'pull-requests' })
  await chat.openFinished()
}

watch(isAuthenticated, (signedIn) => { if (!signedIn) chat.reset() })
watch([isPrReview, hasInstallationNotices], () => { noticesOpen.value = false })
onMounted(() => {
  document.addEventListener('click', onDocumentClick)
  document.addEventListener('keydown', onKeydown)
  window.addEventListener('resize', onResize)
})
onUnmounted(() => {
  document.removeEventListener('click', onDocumentClick)
  document.removeEventListener('keydown', onKeydown)
  window.removeEventListener('resize', onResize)
  chat.reset()
})

function onDocumentClick(event: MouseEvent): void {
  if (event.target instanceof Node
    && !noticesTrigger.value?.contains(event.target)
    && !noticesRegion.value?.contains(event.target)) {
    noticesOpen.value = false
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape' && noticesOpen.value) {
    noticesOpen.value = false
    noticesTrigger.value?.focus()
  }
}
</script>

<style scoped>
.app-pr-workspace {
  position: relative;
  display: flex;
  flex-direction: column;
  height: 100dvh;
  overflow: hidden;
}
.app-pr-workspace > :deep(.app-header) {
  flex: 0 0 auto;
}
.app-pr-workspace > .app-notices {
  position: absolute;
  top: 5rem;
  right: 1rem;
  z-index: 100;
  width: min(32rem, calc(100vw - 2rem));
  max-height: calc(100dvh - 6rem);
  overflow: auto;
  padding: 0.5rem;
  gap: 0.5rem;
  background: var(--color-surface);
  border: 1px solid var(--color-border);
  border-radius: var(--radius-lg);
  box-shadow: 0 6px 24px rgb(0 0 0 / 25%);
}
.app-pr-workspace > .app-notices > :first-child {
  margin-top: 0;
}
.installation-notices-trigger {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 2.5rem;
  height: 2.5rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  color: var(--color-accent);
  background: var(--color-surface);
  cursor: pointer;
}
.chat-trigger {
  position: relative;
  display: inline-flex;
  align-items: center;
  gap: 0.5rem;
  padding: 0.55rem 0.9rem;
  border: 1px solid var(--color-border);
  border-radius: 0.75rem;
  background: var(--color-surface);
  color: var(--color-text-muted);
  font-size: 0.95rem;
  font-weight: 600;
  cursor: pointer;
}
.chat-trigger .chat-trigger-mark {
  position: absolute;
  top: 0.3rem;
  right: 0.3rem;
  width: 0.5rem;
  height: 0.5rem;
  border-radius: 50%;
  background: var(--color-accent);
}
.chat-finished {
  position: fixed;
  bottom: 1rem;
  left: 1rem;
  z-index: 70;
  display: flex;
  align-items: center;
  gap: 0.75rem;
  max-width: min(32rem, calc(100vw - 2rem));
  padding: 0.6rem 0.75rem 0.6rem 1rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  background: var(--color-surface);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
  font-size: 0.85rem;
  overflow-wrap: anywhere;
}
.chat-finished button {
  flex: none;
}
.chat-trigger i {
  color: var(--color-accent);
}
.chat-trigger:hover,
.chat-trigger[aria-expanded='true'] {
  border-color: rgba(34, 211, 238, 0.3);
  background: var(--surface-active);
}
.chat-trigger:focus-visible {
  outline: 2px solid var(--color-accent);
  outline-offset: 2px;
}
.installation-notices-warning {
  color: var(--color-warning);
  border-color: var(--color-warning);
}
.installation-notices-trigger:focus-visible {
  outline: 2px solid var(--color-accent);
  outline-offset: 2px;
}
.app-pr-content {
  flex: 1;
  min-height: 0;
  min-width: 0;
  overflow: hidden;
}
.app-pr-workspace :deep(.app-header) {
  padding: 0.6rem 1rem;
}
@media (max-width: 1100px) {
  .app-compact-header :deep(.app-header) {
      flex-wrap: wrap;
      gap: 0.5rem;
  }
  .app-compact-header :deep(.app-nav) {
      order: 3;
      flex: 0 0 100%;
      flex-wrap: wrap;
      gap: 0.25rem 1rem;
      margin: 0;
  }
  .app-compact-header :deep(.header-actions) {
      margin-left: auto;
      gap: 0.35rem;
  }
}
@media (max-width: 700px) {
  .chat-trigger {
      padding: 0.5rem;
  }
  .chat-trigger > span {
      display: none;
  }
  .app-compact-header :deep(.header-actions .nav-link-button), .app-compact-header :deep(.logout-btn) {
      padding: 0.5rem;
  }
  .app-compact-header :deep(.header-actions .nav-link-button > span:not(.github-icon)), .app-compact-header :deep(.logout-btn > span) {
      display: none;
  }
  .app-compact-header :deep(.app-nav .nav-link) {
      font-size: 0.8rem;
  }
  .app-compact-header :deep(.app-brand) {
      gap: 0.4rem;
  }
  .app-compact-header :deep(.app-icon) {
      width: 1.8rem;
      height: 1.8rem;
  }
  .app-compact-header :deep(.app-title) {
      font-size: 1.1rem;
  }
  .app-compact-header :deep(.app-subtitle) {
      font-size: 0.6rem;
  }
  .app-compact-header :deep(.app-edition-badge) {
      font-size: 0.6rem;
  }
}
.app-footer {
  text-align: center;
  padding: 1rem 2rem;
  font-size: 0.78rem;
  color: var(--color-text-muted);
  opacity: 0.6;
  border-top: 1px solid rgba(255, 255, 255, 0.04);
  margin-top: auto;
}

.footer-link {
  color: var(--color-accent);
  text-decoration: none;
  opacity: 0.8;
  transition: opacity 0.2s;
}

.footer-link:hover {
  opacity: 1;
  text-decoration: underline;
}
</style>
