// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     Represents a daily aggregate of token consumption for a single AI model, scoped to a client.
///     One row per (ClientId, ModelId, LogicalModelName, Date) — updated via upsert on each job completion.
/// </summary>
public sealed class ClientTokenUsageSample
{
    /// <summary>Primary key.</summary>
    public Guid Id { get; set; }

    /// <summary>The client this usage belongs to.</summary>
    public Guid ClientId { get; set; }

    /// <summary>The AI model identifier (e.g. "gpt-4o", "text-embedding-3-small").</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    ///     The logical-model role these tokens were spent under, captured at the time; the empty string for
    ///     raw-model / non-logical-model usage. Part of the aggregate key so usage can be sliced by logical model.
    ///     Non-null (empty rather than null) so the unique index and PostgreSQL <c>ON CONFLICT</c> upsert behave
    ///     normally — NULLs would be treated as distinct and defeat the merge.
    /// </summary>
    public string LogicalModelName { get; set; } = string.Empty;

    /// <summary>
    ///     The provider family the tokens were spent against, captured at the time; the empty string when the
    ///     provider could not be determined. Part of the aggregate key, because the same model id reached through
    ///     two providers is two different bills — a gateway and a direct connection to the same model would
    ///     otherwise merge into one indistinguishable row. Non-null (empty rather than null) so the unique index
    ///     and PostgreSQL <c>ON CONFLICT</c> upsert behave normally.
    /// </summary>
    public string ProviderKind { get; set; } = string.Empty;

    /// <summary>The UTC date on which tokens were consumed.</summary>
    public DateOnly Date { get; set; }

    /// <summary>Total input/prompt tokens consumed on this date by this model for this client (includes the cached portion).</summary>
    public long InputTokens { get; set; }

    /// <summary>Total output/completion tokens consumed on this date by this model for this client (includes the reasoning portion).</summary>
    public long OutputTokens { get; set; }

    /// <summary>Total cache-read input tokens consumed on this date by this model for this client.</summary>
    public long CachedInputTokens { get; set; }

    /// <summary>Total cache-write tokens consumed on this date by this model for this client.</summary>
    public long CacheWriteTokens { get; set; }

    /// <summary>Total reasoning tokens consumed on this date by this model for this client.</summary>
    public long ReasoningTokens { get; set; }

    /// <summary>
    ///     Accumulated estimated USD cost of the tokens consumed on this date by this model for this client.
    ///     Null until a priced contribution is recorded (distinct from a real cost of zero).
    /// </summary>
    public decimal? EstimatedCostUsd { get; set; }

    /// <summary>
    ///     Whether <see cref="EstimatedCostUsd" /> is approximate, because a contribution on this date had no price, no
    ///     reported usage, estimated tokens or a rate that stands in for a missing one. A later exact contribution keeps
    ///     the flag set, because the sum of the day still holds the approximate part.
    /// </summary>
    public bool CostIsApproximate { get; set; }
}
