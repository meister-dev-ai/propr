// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>Client settings that control grouped file reviews.</summary>
/// <param name="Enabled">Whether to review related files together.</param>
/// <param name="MaxInputTokens">The configured input token limit for a group.</param>
public sealed record FileReviewGroupingSettings(bool Enabled, int MaxInputTokens)
{
    /// <summary>The default input token limit for a group.</summary>
    public const int DefaultMaxInputTokens = 80_000;

    /// <summary>The smallest group input token limit a client can configure.</summary>
    public const int MinimumMaxInputTokens = 1_000;

    /// <summary>The largest group input token limit a client can configure.</summary>
    public const int MaximumMaxInputTokens = 100_000;

    /// <summary>The settings for clients and jobs without an explicit grouping configuration.</summary>
    public static FileReviewGroupingSettings Default { get; } = new(false, DefaultMaxInputTokens);
}
