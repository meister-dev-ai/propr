// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>Contains the captured iteration comparison used to recreate the reviewed diff.</summary>
public sealed record AzureDevOpsPublicationContext(int? CompareToIterationId)
{
    /// <summary>The server-captured source revision used by validated replacements.</summary>
    public string? SourceHeadSha { get; init; }

    /// <summary>
    ///     The check run before each thread or reply is written, taken from
    ///     <see cref="MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models.ReviewPublicationContext.BeforeProviderWrite" />.
    /// </summary>
    public Func<CancellationToken, Task>? BeforeWrite { get; init; }
}
