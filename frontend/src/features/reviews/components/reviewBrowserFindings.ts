// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import { matchesFindingRisk, type FindingRiskFilters } from '@/features/reviews/findingRisk'
import type { RetainedFile, RetainedThread } from '@/features/reviews/composables/useRetainedPrData'

/** The filters on the metadata of a finding: its kind, its classification, its outcome and its risk assessment. */
export interface FindingFilters extends FindingRiskFilters {
    kind: string
    severity: string
    outcome: string
}

export interface BrowserFileFilters extends FindingFilters {
    query: string
    presence: string
}

/** The parts of a thread through which a comment of ProPR is matched with its finding; retained and live threads have them. */
export interface FindingThread {
    threadId?: string | null
    filePath?: string | null
    comments?: FindingComment[] | null
}

export interface FindingComment {
    commentId?: string | null
    isAiAuthored?: boolean
    originatingJobId?: string | null
    body?: string | null
}

export function normalizeFilePath(path: string | null | undefined): string {
    return (path ?? '').replaceAll('\\', '/').replace(/^\/+/, '')
}

export function findingOutcome(finding: CodeInsightFinding): string {
    if (finding.rejectionReason?.toLowerCase() === 'redundant') return 'duplicate'
    return finding.disposition?.toLowerCase() ?? 'pending'
}

export function findingLabel(value: string): string {
    const words = value.replace(/([a-z])([A-Z])/g, '$1 $2').replaceAll('-', ' ').toLowerCase()
    return words.charAt(0).toUpperCase() + words.slice(1)
}

function matchingFindings(
    thread: FindingThread,
    comment: FindingComment,
    findings: CodeInsightFinding[],
): CodeInsightFinding[] {
    const root = thread.comments?.[0]
    if (!root?.isAiAuthored || !comment.isAiAuthored) return []
    if (root !== comment && (!root.commentId || root.commentId !== comment.commentId)) return []
    let candidates = findings.filter(finding =>
        normalizeFilePath(finding.filePath) === normalizeFilePath(thread.filePath)
        && (!root.originatingJobId || finding.jobId === root.originatingJobId),
    )
    if (thread.threadId) {
        const byThread = candidates.filter(finding => finding.providerThreadId === thread.threadId)
        if (byThread.length > 0) return byThread
        candidates = candidates.filter(finding => !finding.providerThreadId)
    }
    const text = (comment.body ?? '').trim().replace(/\s+/g, ' ')
    if (!text) return []
    return candidates.filter(finding => finding.message.trim().replace(/\s+/g, ' ') === text)
}

/** Match the original finding without assigning its metadata to human or AI replies. */
export function findingForComment(
    thread: FindingThread,
    comment: FindingComment,
    findings: CodeInsightFinding[],
): CodeInsightFinding | null {
    const matches = matchingFindings(thread, comment, findings)
    return matches.length === 1 ? matches[0]! : null
}

/** Match each comment of the threads with its finding. */
export function commentFindings(
    threads: FindingThread[],
    findings: CodeInsightFinding[],
): Map<FindingComment, CodeInsightFinding | null> {
    const matched = new Map<FindingComment, CodeInsightFinding | null>()
    for (const thread of threads) {
        for (const comment of thread.comments ?? []) matched.set(comment, findingForComment(thread, comment, findings))
    }
    return matched
}

/**
 * The labels of the badge line of a ProPR comment that the matched finding record does not show. The record shows the
 * severity, and with a risk assessment also the risk and the impact, so a record with a risk assessment replaces the
 * badge line. A record without a risk assessment replaces only the severity, and the other labels stay visible.
 */
export function badgesBesideFinding(badges: string[], finding: CodeInsightFinding | null): string[] {
    if (!finding) return badges
    if (finding.riskAssessment) return []
    return badges.filter((badge) => !badge.startsWith('Severity: '))
}

export function findingCountForFile(path: string, threads: RetainedThread[], findings: CodeInsightFinding[]): number {
    const normalized = normalizeFilePath(path)
    const own = findings.filter(finding => normalizeFilePath(finding.filePath) === normalized)
    const unmatched = new Set<string>()
    for (const thread of threads) {
        const root = thread.comments?.[0]
        if (normalizeFilePath(thread.filePath) !== normalized || !root?.isAiAuthored) continue
        if (matchingFindings(thread, root, own).length > 0) continue
        const identity = thread.threadId ? `thread:${thread.threadId}`
            : root.commentId ? `comment:${root.commentId}`
                : JSON.stringify([root.originatingJobId ?? null, thread.line ?? null, (root.body ?? '').trim().replace(/\s+/g, ' ')])
        unmatched.add(identity)
    }
    return new Set(own.map(finding => finding.id)).size + unmatched.size
}

export function filterBrowserFiles<T extends RetainedFile>(
    files: T[],
    threads: RetainedThread[],
    findings: CodeInsightFinding[],
    filters: BrowserFileFilters,
): T[] {
    const query = filters.query.trim().toLowerCase()
    return files.filter(file => {
        const path = normalizeFilePath(file.filePath)
        if (query && !path.toLowerCase().includes(query)) return false
        const ownFindings = findings.filter(finding => normalizeFilePath(finding.filePath) === path)
        const ownThreads = threads.filter(thread => normalizeFilePath(thread.filePath) === path)
        const hasFindings = ownFindings.length > 0 || ownThreads.some(thread => thread.comments?.[0]?.isAiAuthored)
        if (filters.presence === 'findings' && !hasFindings) return false
        if (filters.presence === 'withoutFindings' && hasFindings) return false
        if (filters.presence === 'comments' && !ownThreads.some(thread => thread.comments?.length)) return false
        if (!hasFindingFilters(filters)) return true
        return ownFindings.some(finding => matchesFindingFilters(finding, filters))
    })
}

/** Whether any filter on the metadata of a finding is set. */
export function hasFindingFilters(filters: FindingFilters): boolean {
    return !!(filters.kind || filters.severity || filters.outcome || filters.impact || filters.likelihood || filters.riskSeverity || filters.confidence)
}

/** Whether the finding matches every filter on its metadata that is set. */
export function matchesFindingFilters(finding: CodeInsightFinding, filters: FindingFilters): boolean {
    return (!filters.kind || finding.coreTags.includes(filters.kind))
        && (!filters.severity || finding.severity.toLowerCase() === filters.severity)
        && matchesFindingRisk(finding.riskAssessment, filters)
        && (!filters.outcome || findingOutcome(finding) === filters.outcome
            || finding.disposition?.toLowerCase() === filters.outcome)
}
