// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PersonalScmCredentials;

/// <summary>One repository that a personal token reaches or covers.</summary>
/// <param name="ExternalRepositoryId">The provider's identifier of the repository.</param>
/// <param name="ProjectPath">The path of the repository inside the organization, for example <c>acme/shop</c>.</param>
/// <param name="DisplayName">The name of the repository.</param>
public sealed record PersonalScmRepository(string ExternalRepositoryId, string ProjectPath, string DisplayName);

/// <summary>A personal source-control token of a user, without the token itself.</summary>
/// <param name="Id">The identifier of the stored token.</param>
/// <param name="Provider">The provider family of the host.</param>
/// <param name="HostBaseUrl">The normalized address of the host.</param>
/// <param name="ScopePath">The organization the token is stored for, written as the clients' scopes write it.</param>
/// <param name="DisplayName">The label the user gave the token.</param>
/// <param name="AccountLogin">The account the provider reported for the token at the last verification.</param>
/// <param name="RepositorySelection">Whether the token covers every repository of the organization or a selection.</param>
/// <param name="Repositories">The selected repositories; empty when the token covers every repository.</param>
/// <param name="CreatedAt">When the user stored the token.</param>
/// <param name="UpdatedAt">When the user last changed the token or its coverage.</param>
/// <param name="LastVerifiedAt">When the provider last accepted the token.</param>
/// <param name="LastVerificationError">Why the last verification failed, or null when it succeeded.</param>
public sealed record PersonalScmCredentialDto(
    Guid Id,
    ScmProvider Provider,
    string HostBaseUrl,
    string ScopePath,
    string DisplayName,
    string AccountLogin,
    PersonalScmRepositorySelection RepositorySelection,
    IReadOnlyList<PersonalScmRepository> Repositories,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastVerifiedAt,
    string? LastVerificationError);

/// <summary>A stored personal token together with its protected token value.</summary>
/// <param name="UserId">The user who owns the token.</param>
/// <param name="Credential">The token's description.</param>
/// <param name="ProtectedToken">The token, protected with the user's purpose.</param>
public sealed record StoredPersonalScmCredential(Guid UserId, PersonalScmCredentialDto Credential, string ProtectedToken)
{
    /// <summary>Renders the stored token without the protected value.</summary>
    public override string ToString() =>
        $"{nameof(StoredPersonalScmCredential)} {{ UserId = {this.UserId}, Credential = {this.Credential} }}";
}

/// <summary>An organization on a host for which a user may store a personal token.</summary>
/// <param name="ScopePath">The organization, written as the clients' scopes write it.</param>
/// <param name="DisplayName">The name of the organization.</param>
public sealed record PersonalScmTargetScope(string ScopePath, string DisplayName);

/// <summary>A source-control host that one of the user's clients connects to, with the organizations it covers.</summary>
/// <param name="Provider">The provider family of the host.</param>
/// <param name="HostBaseUrl">The normalized address of the host.</param>
/// <param name="Scopes">The organizations of the host that the user's clients cover.</param>
public sealed record PersonalScmTarget(ScmProvider Provider, string HostBaseUrl, IReadOnlyList<PersonalScmTargetScope> Scopes);

/// <summary>The hosts and organizations for which a user may store personal tokens.</summary>
/// <param name="PersonalTokensPermitted">
///     True when at least one tenant of the user's clients permits personal tokens. When it is false,
///     <paramref name="Targets" /> is empty.
/// </param>
/// <param name="Targets">The hosts and organizations of the user's clients in tenants that permit personal tokens.</param>
public sealed record PersonalScmCredentialOptions(bool PersonalTokensPermitted, IReadOnlyList<PersonalScmTarget> Targets);

/// <summary>The result of checking a token against a host and organization.</summary>
/// <param name="AccountLogin">The account the provider reported for the token.</param>
/// <param name="Repositories">The repositories of the organization that the token reaches.</param>
public sealed record PersonalScmTokenCheck(string AccountLogin, IReadOnlyList<PersonalScmRepository> Repositories);

/// <summary>The result of a verification of a stored token.</summary>
/// <param name="AccountLogin">The account of the token, or null when the provider refused the token.</param>
/// <param name="VerifiedAt">When the provider accepted the token, or null when it refused the token.</param>
/// <param name="Error">Why the provider refused the token, or null when it accepted the token.</param>
public sealed record PersonalScmVerificationResult(string? AccountLogin, DateTimeOffset? VerifiedAt, string? Error)
{
    /// <summary>Describes a token that the provider accepted.</summary>
    public static PersonalScmVerificationResult Accepted(string accountLogin, DateTimeOffset verifiedAt) => new(accountLogin, verifiedAt, null);

    /// <summary>Describes a token that the provider refused.</summary>
    public static PersonalScmVerificationResult Refused(string error) => new(null, null, error);
}

/// <summary>The data a user supplies to store a personal token.</summary>
/// <param name="Provider">The provider family of the host.</param>
/// <param name="HostBaseUrl">The address of the host.</param>
/// <param name="ScopePath">The organization.</param>
/// <param name="DisplayName">The label of the token.</param>
/// <param name="Token">The token.</param>
/// <param name="RepositorySelection">Whether the token covers every repository or a selection.</param>
/// <param name="RepositoryIds">The provider identifiers of the selected repositories.</param>
public sealed record PersonalScmCredentialCreateRequest(
    ScmProvider Provider,
    string HostBaseUrl,
    string ScopePath,
    string DisplayName,
    string Token,
    PersonalScmRepositorySelection RepositorySelection,
    IReadOnlyList<string> RepositoryIds)
{
    /// <summary>Renders the request without the token.</summary>
    public override string ToString() =>
        $"{nameof(PersonalScmCredentialCreateRequest)} {{ Provider = {this.Provider}, ScopePath = {this.ScopePath}, "
        + $"DisplayName = {this.DisplayName}, RepositorySelection = {this.RepositorySelection} }}";
}

/// <summary>The data a user supplies to change a stored personal token.</summary>
/// <param name="DisplayName">The new label of the token.</param>
/// <param name="RepositorySelection">Whether the token covers every repository or a selection.</param>
/// <param name="RepositoryIds">The provider identifiers of the selected repositories.</param>
/// <param name="Token">A replacement token, or null to keep the stored one.</param>
public sealed record PersonalScmCredentialUpdateRequest(
    string DisplayName,
    PersonalScmRepositorySelection RepositorySelection,
    IReadOnlyList<string> RepositoryIds,
    string? Token)
{
    /// <summary>Renders the request without the token.</summary>
    public override string ToString() =>
        $"{nameof(PersonalScmCredentialUpdateRequest)} {{ DisplayName = {this.DisplayName}, "
        + $"RepositorySelection = {this.RepositorySelection}, ReplacesToken = {this.Token is not null} }}";
}

/// <summary>The reasons for which ProPR refuses an operation on a personal token.</summary>
public enum PersonalScmCredentialFailure
{
    /// <summary>No tenant of the user's clients permits personal tokens for the host and organization.</summary>
    NotPermitted,

    /// <summary>The host and organization are not covered by any of the user's clients.</summary>
    UnknownTarget,

    /// <summary>The provider refused the token, or the token does not reach the organization.</summary>
    TokenRejected,

    /// <summary>The request is incomplete or selects repositories that the token does not reach.</summary>
    InvalidRequest,

    /// <summary>The user has no stored token with the given identifier.</summary>
    NotFound,

    /// <summary>ProPR could not reach the host, so the host neither accepted nor refused the token.</summary>
    HostUnreachable,

    /// <summary>The stored token was replaced while ProPR checked it, so the change was not saved.</summary>
    Conflict,
}

/// <summary>The outcome of an update of a stored token.</summary>
public enum PersonalScmCredentialUpdateResult
{
    /// <summary>The store saved the change.</summary>
    Updated,

    /// <summary>The user has no stored token with the given identifier.</summary>
    NotFound,

    /// <summary>The stored token no longer carries the protected value that the update started from.</summary>
    TokenChanged,
}

/// <summary>Reports why ProPR refused an operation on a personal token.</summary>
/// <param name="failure">The reason for the refusal.</param>
/// <param name="message">A message for the user.</param>
public sealed class PersonalScmCredentialException(PersonalScmCredentialFailure failure, string message)
    : Exception(message)
{
    /// <summary>The reason for the refusal.</summary>
    public PersonalScmCredentialFailure Failure { get; } = failure;
}
