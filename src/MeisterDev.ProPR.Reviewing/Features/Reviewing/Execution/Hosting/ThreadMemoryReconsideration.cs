// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.ReviewCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>Checks the findings of a file against the resolved discussions that the thread memory of the client keeps.</summary>
/// <param name="memory">The thread memory.</param>
public sealed class ThreadMemoryReconsideration(IThreadMemoryService memory) : IFindingReconsideration
{
    /// <inheritdoc />
    public Task<ReviewResult> ReconsiderAsync(
        ReviewJob job,
        string filePath,
        string? changeExcerpt,
        ReviewResult result,
        Guid? protocolId,
        float? temperature,
        ReviewSystemContext context,
        CancellationToken ct) =>
        memory.RetrieveAndReconsiderAsync(job.ClientId, job, filePath, changeExcerpt, result, protocolId, ct, temperature, context);
}
