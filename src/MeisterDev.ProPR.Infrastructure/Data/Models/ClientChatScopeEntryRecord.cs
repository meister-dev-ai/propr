// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>
///     One selected part of the chat scope of a client: an SCM scope, a repository in an organization scope, or a ProCursor
///     source. The kind decides which columns are set, as a check constraint requires.
/// </summary>
public sealed class ClientChatScopeEntryRecord
{
    /// <summary>The kind of an entry that selects an SCM scope.</summary>
    public const string ScmScopeKind = "scm_scope";

    /// <summary>The kind of an entry that selects a repository in an organization scope.</summary>
    public const string RepositoryKind = "repository";

    /// <summary>The kind of an entry that selects a ProCursor source.</summary>
    public const string ProCursorSourceKind = "procursor_source";

    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public string Kind { get; set; } = ScmScopeKind;

    /// <summary>The SCM scope of a scope entry or of a repository entry. The connection of the repository is the connection of the scope.</summary>
    public Guid? ScmScopeId { get; set; }

    public Guid? ProCursorSourceId { get; set; }
    public string? ProviderScopePath { get; set; }
    public string? ProviderProjectKey { get; set; }
    public string? RepositoryId { get; set; }
    public string? DisplayPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ClientRecord? Client { get; set; }
    public ClientScmScopeRecord? ScmScope { get; set; }
    public ProCursorKnowledgeSource? ProCursorSource { get; set; }
}
