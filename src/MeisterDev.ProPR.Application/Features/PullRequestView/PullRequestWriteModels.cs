// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The personal token with which a user writes on a pull request.</summary>
/// <param name="Token">The token in plain text, restored for this write only.</param>
public sealed record ProviderWriteCredential(string Token)
{
    /// <summary>Renders the credential without the token.</summary>
    public override string ToString() => $"{nameof(ProviderWriteCredential)} {{ Token = *** }}";
}

/// <summary>Why a provider did not carry out a write with a personal token.</summary>
public enum PullRequestWriteFailure
{
    /// <summary>The provider refused the token, for example because it expired or was revoked.</summary>
    TokenRefused = 0,

    /// <summary>The token or its account lacks a permission that the write needs.</summary>
    TokenPermission = 1,

    /// <summary>The provider limited the rate of requests of the token's account.</summary>
    Throttled = 2,

    /// <summary>The provider no longer knows the thread or the pull request.</summary>
    NotFound = 3,

    /// <summary>The token belongs to the account of the client's connection, whose comments the PR view shows as ProPR's.</summary>
    SameAccountAsConnection = 4,

    /// <summary>The provider refused the request itself, for example its body.</summary>
    Rejected = 5,

    /// <summary>The request reached the provider, but no answer confirmed the write.</summary>
    Unconfirmed = 6,

    /// <summary>The provider could not be reached or failed before ProPR sent the write.</summary>
    Unavailable = 7,

    /// <summary>The connection of the client could not be verified, so ProPR cannot resolve the pull request.</summary>
    ConnectionUnavailable = 8,

    /// <summary>The provider refused the position of a comment on lines of a file.</summary>
    AnchorRefused = 9,

    /// <summary>The provider reports another head commit than the revision of a comment on lines of a file.</summary>
    RevisionChanged = 10,

    /// <summary>The pull request is not in a state that allows the vote, for example because it was merged or closed.</summary>
    StateChanged = 11,

    /// <summary>The provider does not accept the vote from the author of the pull request.</summary>
    OwnPullRequest = 12,

    /// <summary>The provider has no such vote, for example because its version predates the request.</summary>
    ActionUnsupported = 13,

    /// <summary>A branch policy, a missing approval, a check or an open discussion keeps the provider from merging.</summary>
    MergeBlocked = 14,

    /// <summary>The source and the target branch of the pull request have conflicts.</summary>
    MergeConflict = 15,

    /// <summary>The repository does not allow the merge strategy or the squash setting of the merge.</summary>
    StrategyNotAllowed = 16,
}

/// <summary>A write with a personal token that the provider did not carry out.</summary>
/// <remarks>
///     The message describes the cause for the user and holds no provider response text, no token and no comment text.
/// </remarks>
public sealed class PullRequestWriteException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failure">The cause.</param>
    /// <param name="message">The description for the user.</param>
    /// <param name="retryAfter">For a throttled write, how long the provider asks to wait, when it said so.</param>
    /// <param name="providerStatus">The HTTP status of the provider answer, when there was one.</param>
    /// <param name="innerException">The exception of the provider call, if any.</param>
    public PullRequestWriteException(
        PullRequestWriteFailure failure,
        string message,
        TimeSpan? retryAfter = null,
        int? providerStatus = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        this.Failure = failure;
        this.RetryAfter = retryAfter;
        this.ProviderStatus = providerStatus;
    }

    /// <summary>The cause.</summary>
    public PullRequestWriteFailure Failure { get; }

    /// <summary>For a throttled write, how long the provider asks to wait, or null when it did not say.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The HTTP status of the provider answer, or null when there was no answer.</summary>
    public int? ProviderStatus { get; }
}

/// <summary>What a user writes with a personal token, which decides the code of the role refusal and the wording of every refusal.</summary>
public enum PullRequestWritePurpose
{
    /// <summary>Comments, replies, status changes, and edits and deletions of own comments.</summary>
    Comment = 0,

    /// <summary>Votes and changes of the state of the pull request.</summary>
    Action = 1,
}

/// <summary>The codes with which ProPR refuses a write with a personal token before it addresses the provider.</summary>
public static class PullRequestWriteRefusals
{
    /// <summary>The tenant of the client does not permit personal tokens.</summary>
    public const string PersonalTokensDisabled = "personal_tokens_disabled";

    /// <summary>No personal token of the caller covers the repository of the pull request.</summary>
    public const string NoCoveringToken = "no_covering_token";

    /// <summary>The provider refused the covering token at its last check or at this write.</summary>
    public const string TokenRefused = "token_refused";

    /// <summary>The covering token belongs to the account with which ProPR posts in the client.</summary>
    public const string SameAccountAsConnection = "same_account_as_connection";

    /// <summary>ProPR cannot read the pull request live with a connection of the client.</summary>
    public const string NotLive = "not_live";

    /// <summary>
    ///     The installation has no license for pull request actions, so ProPR writes nothing on a pull request. The access
    ///     answers of the PR view carry this code, and a write answers 409 with <c>premium_feature_unavailable</c>.
    /// </summary>
    public const string Unlicensed = "unlicensed";
}

/// <summary>Why ProPR does not write with a personal token, with a message for the user.</summary>
/// <param name="Code">The code of the refusal.</param>
/// <param name="Message">What the user needs to know or do.</param>
public sealed record PullRequestWriteRefusal(string Code, string Message);

/// <summary>The outcome of the checks of a write that do not depend on what the write changes.</summary>
/// <param name="Refusal">The first failing check, or null when the user can write.</param>
/// <param name="Token">
///     The covering token that ProPR would use; also set with <see cref="PullRequestWriteRefusals.TokenRefused" /> for the
///     token whose refusal the message names, and null with every other refusal.
/// </param>
public sealed record PullRequestWriteCheck(PullRequestWriteRefusal? Refusal, PersonalScmCredentialDto? Token);

/// <summary>The stored personal token of a write and the token in plain text for this write.</summary>
/// <param name="Stored">The stored token, whose refusal ProPR records when the provider refuses it.</param>
/// <param name="Credential">The token in plain text.</param>
public sealed record PullRequestWriteToken(StoredPersonalScmCredential Stored, ProviderWriteCredential Credential);
