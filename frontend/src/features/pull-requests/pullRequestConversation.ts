// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import {
    findingForComment,
    hasFindingFilters,
    matchesFindingFilters,
    normalizeFilePath,
    type FindingFilters,
} from '@/features/reviews/components/reviewBrowserFindings'
import { isFileInFolder } from '@/features/reviews/components/retainedFileTree'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type { PullRequestViewComment, PullRequestViewThread } from '@/services/pullRequestViewService'

/** The selection of the conversation filter: every thread, open threads, resolved threads, or the provider activity. */
export type ConversationSelection = 'all' | 'open' | 'resolved' | 'activity'

/** The part of the conversation that the side list selects. */
export type ConversationPlace =
    | { kind: 'all' }
    | { kind: 'general' }
    | { kind: 'folder'; path: string }
    | { kind: 'file'; path: string }

export interface ConversationFilters extends FindingFilters {
    selection: ConversationSelection
    /** Empty for every author, `propr` for ProPR, `people` for people, or `person:<login>` for one person. */
    author: string
    query: string
}

export const EMPTY_CONVERSATION_FILTERS: Readonly<ConversationFilters> = {
    selection: 'all', author: '', query: '', kind: '', severity: '', outcome: '', impact: '', likelihood: '', riskSeverity: '', confidence: '',
}

export const PROPR_AUTHOR = 'propr'
export const PEOPLE_AUTHOR = 'people'
const PERSON_PREFIX = 'person:'

export type FindingClassification = 'error' | 'warning' | 'info' | 'suggestion'
export const FINDING_CLASSIFICATIONS: readonly FindingClassification[] = ['error', 'warning', 'info', 'suggestion']

// On Azure DevOps, a thread that waits for an answer has the status Active or Pending. The readers of the other
// providers write Active for an unresolved thread.
const OPEN_STATUSES = new Set(['active', 'pending'])

/**
 * Whether a thread counts as open or as resolved, or null for a thread without a status, such as a general comment.
 * A status other than an open one counts as resolved, so the Azure DevOps states "won't fix", "closed" and "by design"
 * appear under Resolved threads.
 */
export function statusGroup(status: string | null | undefined): 'open' | 'resolved' | null {
    if (!status) return null
    return OPEN_STATUSES.has(status.toLowerCase()) ? 'open' : 'resolved'
}

function startOf(thread: PullRequestViewThread): number {
    const time = Date.parse(thread.comments[0]?.publishedAt ?? thread.updatedAt ?? '')
    return Number.isNaN(time) ? Number.MAX_SAFE_INTEGER : time
}

/**
 * The threads in the order of their first comment. The conversation merges general comments, review summaries and
 * file threads, which the providers return from separate lists, so the time orders them in one stream.
 */
export function orderedThreads(threads: readonly PullRequestViewThread[]): PullRequestViewThread[] {
    return [...threads].sort((left, right) => startOf(left) - startOf(right))
}

// Azure DevOps records a vote as a system comment such as "Bob Example voted 10".
const VOTE = /^(.*\S) voted (-?\d{1,2})\.?$/
const VOTES: Record<string, string> = {
    '10': 'approved',
    '5': 'approved with suggestions',
    '0': 'reset the vote',
    '-5': 'is waiting for the author',
    '-10': 'rejected',
}
const MARKDOWN_PUNCTUATION = /[\\`*_{}[\]()#+\-.!|<>]/g

/** An entry of the provider activity, such as a vote or a push. */
export interface ActivityEntry {
    key: string
    comment: PullRequestViewComment
    /** The entry in markdown: the vote as words, prefixed with the author when the provider wrote the text without one. */
    text: string
}

/**
 * The text of an activity entry. A vote of Azure DevOps reads as words, so "voted -5" becomes "is waiting for the
 * author". The provider writes the name of the actor into the text on Azure DevOps and not on GitLab, so the author is
 * put in front of a text that does not start with it.
 */
export function activityText(comment: Pick<PullRequestViewComment, 'body' | 'authorDisplayName'>): string {
    const body = comment.body.trim()
    const vote = VOTE.exec(body)
    const words = vote ? VOTES[vote[2]!] : undefined
    const text = vote && words ? `${vote[1]} ${words}` : body
    const author = comment.authorDisplayName.trim()
    return !author || text.startsWith(author) ? text : `${author.replace(MARKDOWN_PUNCTUATION, '\\$&')} ${text}`
}

/** The entries of the provider activity in the order of their time. */
export function activityEntries(threads: readonly PullRequestViewThread[]): ActivityEntry[] {
    const entries = threads
        .filter((thread) => thread.kind === 'activity')
        .flatMap((thread, threadIndex) => thread.comments.map((comment, commentIndex) => ({
            key: `${thread.threadId ?? threadIndex}:${comment.commentId ?? commentIndex}`,
            comment,
            text: activityText(comment),
        })))
    return entries.sort((left, right) => (left.comment.publishedAt ?? '').localeCompare(right.comment.publishedAt ?? ''))
}

/** An entry of the author filter. */
export interface AuthorOption {
    value: string
    label: string
}

/** The choices of the author filter: every author, ProPR, people, and each person who wrote in the conversation. */
export function authorOptions(threads: readonly PullRequestViewThread[]): AuthorOption[] {
    const people = new Map<string, string>()
    for (const comment of threads.flatMap((thread) => thread.comments)) {
        if (comment.isAiAuthored || !comment.authorIdentity || people.has(comment.authorIdentity)) continue
        people.set(comment.authorIdentity, comment.authorDisplayName || comment.authorIdentity)
    }
    const persons = [...people.entries()]
        .map(([login, name]) => ({ value: PERSON_PREFIX + login, label: name }))
        .sort((left, right) => left.label.localeCompare(right.label))
    return [
        { value: '', label: 'Any author' },
        { value: PROPR_AUTHOR, label: 'ProPR' },
        { value: PEOPLE_AUTHOR, label: 'People' },
        ...persons,
    ]
}

function writtenBy(comment: PullRequestViewComment, author: string): boolean {
    if (!author) return true
    if (author === PROPR_AUTHOR) return comment.isAiAuthored
    if (author === PEOPLE_AUTHOR) return !comment.isAiAuthored && !comment.isSystem
    return !comment.isAiAuthored && PERSON_PREFIX + comment.authorIdentity === author
}

function contains(text: string | null | undefined, query: string): boolean {
    return (text ?? '').toLowerCase().includes(query)
}

function commentMatches(comment: PullRequestViewComment, query: string): boolean {
    return contains(comment.authorIdentity, query) || contains(comment.authorDisplayName, query) || contains(comment.body, query)
}

/** Whether the text contains the search of the filters; an empty search matches every text. */
export function matchesQuery(text: string | null | undefined, filters: Pick<ConversationFilters, 'query'>): boolean {
    const query = filters.query.trim().toLowerCase()
    return !query || contains(text, query)
}

function inPlace(thread: Pick<PullRequestViewThread, 'filePath'>, place: ConversationPlace): boolean {
    switch (place.kind) {
        case 'general':
            return !thread.filePath
        case 'folder':
            return isFileInFolder(thread.filePath, place.path)
        case 'file':
            return !!thread.filePath && normalizeFilePath(thread.filePath) === normalizeFilePath(place.path)
        default:
            return true
    }
}

/** The finding of the first comment of a thread, when ProPR started the thread and Code Insights recorded the finding. */
export function threadFinding(thread: PullRequestViewThread, findings: readonly CodeInsightFinding[]): CodeInsightFinding | null {
    const root = thread.comments[0]
    return root ? findingForComment(thread, root, [...findings]) : null
}

/**
 * Whether a thread matches the filters and the place. A thread matches an author when that author wrote one of its
 * comments, and a search when its path, an author or a comment text contains it. With a filter on finding metadata,
 * a thread matches when the finding of its first comment matches.
 */
export function matchesThread(
    thread: PullRequestViewThread,
    filters: ConversationFilters,
    place: ConversationPlace,
    finding: CodeInsightFinding | null,
): boolean {
    if (thread.kind === 'activity' || filters.selection === 'activity') return false
    if (filters.selection !== 'all' && statusGroup(thread.status) !== filters.selection) return false
    if (!inPlace(thread, place)) return false
    if (filters.author && !thread.comments.some((comment) => writtenBy(comment, filters.author))) return false
    const query = filters.query.trim().toLowerCase()
    if (query && !contains(thread.filePath, query) && !thread.comments.some((comment) => commentMatches(comment, query))) return false
    return !hasFindingFilters(filters) || (!!finding && matchesFindingFilters(finding, filters))
}

/**
 * Whether an activity entry matches the filters and the place. Activity belongs to the pull request as a whole and
 * carries no finding, so a file, a folder, an open or resolved selection or a filter on finding metadata excludes it.
 */
export function matchesActivity(entry: ActivityEntry, filters: ConversationFilters, place: ConversationPlace): boolean {
    if (filters.selection === 'open' || filters.selection === 'resolved') return false
    if (place.kind === 'folder' || place.kind === 'file' || hasFindingFilters(filters)) return false
    if (filters.author && !writtenBy(entry.comment, filters.author)) return false
    const query = filters.query.trim().toLowerCase()
    return !query || contains(entry.text, query) || commentMatches(entry.comment, query)
}

/**
 * Whether a general comment that the user drafted matches the filters and the place. A draft has no finding, and it counts
 * as an open thread of the user.
 */
export function matchesDraft(text: string | null, ownLogin: string | null, filters: ConversationFilters, place: ConversationPlace): boolean {
    if (filters.selection === 'activity' || filters.selection === 'resolved') return false
    if (place.kind === 'folder' || place.kind === 'file' || hasFindingFilters(filters)) return false
    if (filters.author && filters.author !== PEOPLE_AUTHOR && filters.author !== PERSON_PREFIX + ownLogin) return false
    return matchesQuery(text, filters)
}

/** The number of findings of each classification among the threads that ProPR started. */
export function classificationCounts(
    threads: readonly PullRequestViewThread[],
    findings: readonly CodeInsightFinding[],
): Record<FindingClassification, number> {
    const counted = new Map<string, CodeInsightFinding>()
    for (const thread of threads) {
        const finding = threadFinding(thread, findings)
        if (finding) counted.set(finding.id, finding)
    }
    const counts: Record<FindingClassification, number> = { error: 0, warning: 0, info: 0, suggestion: 0 }
    for (const finding of counted.values()) {
        const classification = finding.severity.toLowerCase() as FindingClassification
        if (classification in counts) counts[classification] += 1
    }
    return counts
}
