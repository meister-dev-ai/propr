// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>Normalized request used to create review-context tools for one code review execution.</summary>
public sealed record ReviewContextToolsRequest(
    CodeReviewRef CodeReview,
    string SourceBranch,
    int IterationId,
    Guid? ClientId,
    IReadOnlyList<Guid>? KnowledgeSourceIds = null,
    string? ProviderScopePath = null,
    string? TargetBranch = null,
    IReadOnlyList<ChangedPathSnapshot>? ChangedPathSnapshots = null,
    bool EnableRepositoryDiscoveryCache = true,
    IReviewRepositoryWorkspace? Workspace = null,
    ReviewRepositoryWorkspaceLease? WorkspaceLease = null,
    ReviewWorkspaceFailure? WorkspaceFailure = null,
    int? MaxFileSizeBytes = null);
