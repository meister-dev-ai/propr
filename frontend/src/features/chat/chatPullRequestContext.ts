// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { readonly, ref, shallowRef } from 'vue'
import type { PostedDraft } from '@/features/pull-requests/usePullRequestReviewDrafts'
import type { ChatPullRequest, ChatViewContext } from '@/services/chatService'

/** The pull request that the PR view shows, with the client and the place in the view. */
export interface ChatPullRequestContext {
  clientId: string
  pullRequest: ChatPullRequest
  /** The path of the repository, such as `acme/shop`. */
  repositoryPath: string
  view: ChatViewContext
}

const current = shallowRef<ChatPullRequestContext | null>(null)

/** The pull request of the open PR view, or null on every other page. */
export const chatPullRequestContext = readonly(current)

/** Sets the pull request while the PR view shows it, and clears it with null when the view closes. */
export function setChatPullRequestContext(context: ChatPullRequestContext | null): void {
  current.value = context
}

/** A comment of the chat that the user added to the review or posted. */
export interface ChatCommentWrite {
  clientId: string
  pullRequest: ChatPullRequest
  /** The comment that the provider confirmed, or null for a comment that is only in the review. */
  posted: PostedDraft | null
}

const written = shallowRef<ChatCommentWrite | null>(null)
const changes = ref(0)

/** The last comment that the user added to a review or posted in the chat, so an open PR view reads its review again. */
export const chatCommentWrite = readonly(written)

export function reportChatCommentWrite(write: ChatCommentWrite): void {
  written.value = { ...write }
}

/** Counts the changes of the review in the PR view, so the chat panel reads again what became of its comments. */
export const reviewDraftChanges = readonly(changes)

export function reportReviewDraftChange(): void {
  changes.value += 1
}

export function samePullRequest(left: ChatPullRequest | null | undefined, right: ChatPullRequest | null | undefined): boolean {
  return !!left && !!right
    && left.provider === right.provider
    && left.hostBaseUrl.replace(/\/+$/, '').toLowerCase() === right.hostBaseUrl.replace(/\/+$/, '').toLowerCase()
    && left.repositoryId.toLowerCase() === right.repositoryId.toLowerCase()
    && left.number === right.number
}
