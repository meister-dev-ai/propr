// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>
///     Result of an AI evaluation of a single pull-request comment thread.
/// </summary>
/// <param name="IsResolved">
///     <c>true</c> when the AI concludes the original issue has been addressed;
///     <c>false</c> when the thread should remain open.
/// </param>
/// <param name="ReplyText">
///     Optional reply text for the AI to post in the thread.
///     Used when <see cref="IsResolved" /> is <c>true</c> and the client's
///     <c>CommentResolutionBehavior</c> is <c>WithReply</c>, or for conversational responses.
///     <c>null</c> when no reply is needed.
/// </param>
/// <param name="InputTokens">
///     Input token count reported by the AI provider for this evaluation, or <see langword="null" />
///     when usage data is unavailable. Used for protocol recording and cost attribution.
/// </param>
/// <param name="OutputTokens">
///     Output token count reported by the AI provider for this evaluation, or <see langword="null" />.
/// </param>
/// <param name="CachedInputTokens">Cache-read input token count reported for this evaluation, or <see langword="null" />.</param>
/// <param name="CacheWriteTokens">Cache-write token count reported for this evaluation, or <see langword="null" />.</param>
/// <param name="ReasoningTokens">Reasoning token count reported for this evaluation, or <see langword="null" />.</param>
/// <param name="Calls">
///     What each model call of this evaluation reported, in the order they were made, when the evaluation
///     required more than one. <see langword="null" /> for the single-call case, which covers most of them.
///     The token fields above hold the total across every call, because that total is what the client is
///     billed.
/// </param>
/// <param name="AnswerMissing">
///     <see langword="true" /> when a developer waits for an answer and the evaluation ended without one, because the
///     model requested more code and the call that was to produce the answer failed or returned no answer. The tokens
///     are spent, and the thread needs another evaluation.
/// </param>
/// <param name="StoppedByBudget">
///     <see langword="true" /> when a hard budget cap refused a further model call of this evaluation.
/// </param>
public sealed record ThreadResolutionResult(
    bool IsResolved,
    string? ReplyText,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedInputTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    IReadOnlyList<ThreadResolutionCall>? Calls = null,
    bool AnswerMissing = false,
    bool StoppedByBudget = false)
{
    /// <summary>How many model calls this evaluation spent.</summary>
    public int ModelCallCount => this.Calls?.Count ?? 1;
}

/// <summary>
///     What one model call within a thread evaluation reported, so a trace can show each call separately
///     rather than combining an evaluation that requested more code into a single indistinguishable row.
/// </summary>
/// <param name="InputTokens">Input token count reported for this call, or <see langword="null" />.</param>
/// <param name="OutputTokens">Output token count reported for this call, or <see langword="null" />.</param>
/// <param name="CachedInputTokens">Cache-read input token count reported for this call, or <see langword="null" />.</param>
/// <param name="CacheWriteTokens">Cache-write token count reported for this call, or <see langword="null" />.</param>
/// <param name="ReasoningTokens">Reasoning token count reported for this call, or <see langword="null" />.</param>
public sealed record ThreadResolutionCall(
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedInputTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null);
