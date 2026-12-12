// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type {
    PullRequestActionAccess,
    PullRequestMergeRequest,
    PullRequestMergeStrategy,
    PullRequestSquashMode,
} from '@/services/pullRequestActionsService'

/** The longest reason of a bypass of branch policies that ProPR accepts. */
export const BYPASS_REASON_LIMIT = 500

/** The longest message of a merge commit that ProPR accepts. */
export const MERGE_MESSAGE_LIMIT = 8_000

/** The choices of the user in the merge dialog. */
export interface MergeForm {
    strategy: string | null
    squash: boolean
    deleteSourceBranch: boolean
    message: string
    transitionWorkItems: boolean
    bypass: boolean
    bypassReason: string
}

/** The fields of the merge dialog, as the merge options of the repository and the access of the user decide them. */
export interface MergeFields {
    /** The strategies of the selector. GitLab has no selector, because the project fixes its merge method. */
    strategies: PullRequestMergeStrategy[]
    /** The merge method of a GitLab project, which the dialog names in a line, or null. */
    method: string | null
    /** `optional` for the squash checkbox of GitLab, `always` or `never` for a line, null on the other providers. */
    squash: PullRequestSquashMode | null
    /** Whether the dialog offers the deletion of the source branch. ProPR deletes no branch of a fork. */
    deletion: boolean
    /** Whether the repository deletes merged branches itself, so the box is checked and disabled. */
    deletionFixed: boolean
    /** Whether the provider takes a message for the merge commit. */
    message: boolean
    /** Whether the dialog offers to complete the linked work items, which Azure DevOps does with linked work items. */
    workItems: boolean
    /** Whether ProPR offers the user a completion despite blocking branch policies. */
    bypass: boolean
    /** A note on the merge options, such as strategies that ProPR could not read, or null. */
    note: string | null
}

const NO_FIELDS: MergeFields = {
    strategies: [],
    method: null,
    squash: null,
    deletion: false,
    deletionFixed: false,
    message: false,
    workItems: false,
    bypass: false,
    note: null,
}

/**
 * The fields of the merge dialog. Without a readiness the dialog has no fields, because ProPR knows neither the head
 * commit nor the merge options.
 */
export function mergeFields(access: PullRequestActionAccess | null, linkedWorkItems: boolean): MergeFields {
    const options = access?.readiness?.mergeOptions
    if (!access || !options) return NO_FIELDS
    const gitLab = access.provider === 'gitLab'
    const deletion = options.deleteSourceBranch
    return {
        strategies: gitLab ? [] : options.strategies,
        method: gitLab ? options.strategies[0]?.label ?? null : null,
        squash: options.squash?.mode ?? null,
        deletion: deletion.available,
        deletionFixed: deletion.available && deletion.fixed,
        message: options.takesMessage,
        workItems: options.transitionWorkItems && linkedWorkItems,
        bypass: access.bypass?.available ?? false,
        note: options.note,
    }
}

// The strategy of the repository when the repository allows it, otherwise the first strategy that it allows. The
// readiness gives the repository default where the provider has one and the default of the API otherwise.
function defaultStrategy(strategies: readonly PullRequestMergeStrategy[], preferred: string | null): string | null {
    if (strategies.some((strategy) => strategy.name === preferred)) return preferred
    return strategies[0]?.name ?? null
}

/**
 * The choices with which the dialog opens: the default strategy and squash setting of the repository, the branch
 * deletion after the default of the repository, an empty message, no transition of work items and no bypass.
 */
export function defaultMergeForm(access: PullRequestActionAccess | null, fields: MergeFields): MergeForm {
    const options = access?.readiness?.mergeOptions ?? null
    const squash = options?.squash ?? null
    return {
        strategy: defaultStrategy(fields.strategies, options?.defaultStrategy ?? null),
        squash: squash ? squash.mode === 'always' || (squash.mode === 'optional' && squash.default) : false,
        deleteSourceBranch: fields.deletion && (fields.deletionFixed || (options?.deleteSourceBranch.default ?? false)),
        message: '',
        transitionWorkItems: false,
        bypass: false,
        bypassReason: '',
    }
}

/**
 * Keeps the choices of the user that the merge options still allow, and returns the others to the defaults: a strategy
 * that the repository no longer allows, a squash setting that the project fixes, a branch deletion that the repository
 * fixes or that is not offered, and a bypass or transition of work items that the dialog no longer offers. While the
 * merge options are unknown, such as after a read without a readiness, the choices stay as the user set them.
 */
export function normalizeMergeForm(form: MergeForm, access: PullRequestActionAccess | null, fields: MergeFields): MergeForm {
    if (!access?.readiness?.mergeOptions) return form
    const defaults = defaultMergeForm(access, fields)
    let deleteSourceBranch = form.deleteSourceBranch
    if (!fields.deletion) deleteSourceBranch = false
    else if (fields.deletionFixed) deleteSourceBranch = true
    return {
        ...form,
        strategy: fields.strategies.some((strategy) => strategy.name === form.strategy) ? form.strategy : defaults.strategy,
        squash: fields.squash === 'optional' ? form.squash : defaults.squash,
        deleteSourceBranch,
        transitionWorkItems: fields.workItems && form.transitionWorkItems,
        bypass: fields.bypass && form.bypass,
    }
}

/** Whether the choices can be sent: a checked bypass needs a reason, and the message and the reason keep their limits. */
export function mergeFormComplete(form: MergeForm, fields: MergeFields): boolean {
    if (form.message.length > MERGE_MESSAGE_LIMIT) return false
    if (!(fields.bypass && form.bypass)) return true
    const reason = form.bypassReason.trim()
    return reason.length > 0 && reason.length <= BYPASS_REASON_LIMIT
}

/**
 * The merge request of the choices. The request names only what the dialog shows: the strategy of the selector, the
 * squash setting of a GitLab project that makes it optional, the branch deletion when the repository does not fix it,
 * the message when it holds text, the transition of linked Azure DevOps work items, and the bypass with its reason. An
 * option that the request leaves out takes the default of the repository, and an empty message lets the provider write
 * its default message.
 */
export function mergeRequestOf(form: MergeForm, fields: MergeFields, headSha: string): PullRequestMergeRequest {
    const request: PullRequestMergeRequest = { headSha }
    if (form.strategy && fields.strategies.some((strategy) => strategy.name === form.strategy)) request.strategy = form.strategy
    if (fields.squash === 'optional') request.squash = form.squash
    if (fields.deletion && !fields.deletionFixed) request.deleteSourceBranch = form.deleteSourceBranch
    if (fields.message && form.message.trim()) request.message = form.message
    if (fields.workItems) request.transitionWorkItems = form.transitionWorkItems
    if (fields.bypass && form.bypass) {
        request.bypassPolicies = true
        request.bypassReason = form.bypassReason.trim()
    }
    return request
}

/** A commit as the merge dialog names it: the first seven characters of its hash. */
export function shortSha(sha: string): string {
    return sha.slice(0, 7)
}
