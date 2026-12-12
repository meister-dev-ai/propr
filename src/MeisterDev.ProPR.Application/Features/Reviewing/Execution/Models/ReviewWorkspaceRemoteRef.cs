// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Provider-resolved git remote information used to hydrate a local review workspace.
/// </summary>
public sealed record ReviewWorkspaceRemoteRef(
    ScmProvider Provider,
    string RemoteUrl,
    IReadOnlyList<string> FetchRefSpecs,
    string RepositoryKey,
    string CredentialScopeKey,
    bool SupportsLocalFetch,
    string? ProjectOrNamespace = null,
    string? AuthorizationHeader = null);
