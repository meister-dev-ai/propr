// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;

/// <summary>Resolves the registered file-by-file Reviewing pipeline profiles.</summary>
public interface IReviewPipelineProfileProvider
{
    /// <summary>Returns the registered file-by-file pipeline profiles.</summary>
    IReadOnlyList<ReviewPipelineProfile> GetProfiles();
}
