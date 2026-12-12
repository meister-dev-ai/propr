// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>EF persistence model for a personal source-control token of a user.</summary>
public sealed class UserScmCredentialRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public ScmProvider Provider { get; set; }
    public string HostBaseUrl { get; set; } = string.Empty;
    public string ScopePath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AccountLogin { get; set; } = string.Empty;

    /// <summary>The token, protected with the purpose of its user.</summary>
    public string ProtectedToken { get; set; } = string.Empty;

    public PersonalScmRepositorySelection RepositorySelection { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastVerifiedAt { get; set; }
    public string? LastVerificationError { get; set; }

    public AppUserRecord? User { get; set; }
    public ICollection<UserScmCredentialRepositoryRecord> Repositories { get; set; } = [];
}

/// <summary>EF persistence model for one repository selected for a personal source-control token.</summary>
public sealed class UserScmCredentialRepositoryRecord
{
    public Guid CredentialId { get; set; }
    public string ExternalRepositoryId { get; set; } = string.Empty;
    public string ProjectPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    public UserScmCredentialRecord? Credential { get; set; }
}
