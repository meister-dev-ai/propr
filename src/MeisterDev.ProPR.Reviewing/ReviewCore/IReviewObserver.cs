// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.ReviewCore;

/// <summary>
///     Receives what a review reports while it runs. A host that keeps statistics implements it. The review itself does not
///     change when no observer is given.
/// </summary>
public interface IReviewObserver
{
    /// <summary>Reports that the review of a file has completed with a model.</summary>
    /// <param name="job">The review.</param>
    /// <param name="filePath">The path of the file.</param>
    /// <param name="modelId">The model that reviewed the file.</param>
    /// <param name="logicalModelName">The name of the role that selected the model, when a role selected it.</param>
    /// <param name="ct">Cancellation token.</param>
    Task FileReviewedAsync(ReviewJob job, string filePath, string modelId, string? logicalModelName, CancellationToken ct);

    /// <summary>
    ///     Reports a model answer whose tokens belong to no file, for example the answer of the triage. The tokens of a file
    ///     review are recorded on the trace of the file.
    /// </summary>
    /// <param name="clientId">The client whose configuration selected the model.</param>
    /// <param name="runtime">The model that answered.</param>
    /// <param name="response">The answer. It can be <see langword="null" /> when the call returned nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ModelAnsweredAsync(Guid clientId, IResolvedAiChatRuntime runtime, ChatResponse? response, CancellationToken ct);
}
