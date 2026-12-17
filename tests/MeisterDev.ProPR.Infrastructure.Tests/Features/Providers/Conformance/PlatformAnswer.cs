// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>What a platform does with a write, in terms that every platform shares. The format of each answer is the one of the platform.</summary>
public enum PlatformAnswer
{
    /// <summary>The platform carries out the write and confirms it.</summary>
    Done = 0,

    /// <summary>The platform names the account of the source control connection as the account of the personal token.</summary>
    SameAccount,

    /// <summary>The platform refuses the personal token in the check of its account before the write.</summary>
    TokenRefusedAtCheck,

    /// <summary>The platform limits the requests in the check of the account of the token and names the time to wait.</summary>
    RateLimitAtCheck,

    /// <summary>The platform fails in the check of the account of the token.</summary>
    FailureAtCheck,

    /// <summary>The platform refuses the token of the source control connection.</summary>
    ConnectionRefused,

    /// <summary>The platform refuses the personal token at the write, for example because it was revoked after the check.</summary>
    RefusedToken,

    /// <summary>The token or its account lacks the permission for the write.</summary>
    MissingPermission,

    /// <summary>The platform does not know the pull request, the thread or the comment of the write.</summary>
    MissingObject,

    /// <summary>The platform limits the requests at the write and names the time to wait.</summary>
    RateLimit,

    /// <summary>The platform fails with HTTP 500 and an error in its own format.</summary>
    InternalFailure,

    /// <summary>A gateway in front of the platform answers with HTTP 503 and a page of its own, so the write may have happened.</summary>
    GatewayFailure,

    /// <summary>The connection breaks after the platform received the write.</summary>
    LostAnswer,

    /// <summary>The platform receives the write and does not answer before the time limit of the client.</summary>
    NoAnswerInTime,

    /// <summary>The platform cannot be reached, so it does not receive the write.</summary>
    Unreachable,

    /// <summary>The platform refuses the content of the write.</summary>
    RefusedRequest,

    /// <summary>The platform answers with a success status, and the answer does not show the change.</summary>
    NoConfirmation,

    /// <summary>The pull request has another state than at the time of the check, for example because someone merged it.</summary>
    ChangedState,

    /// <summary>The source branch has new commits since the commit that the write names.</summary>
    ChangedRevision,

    /// <summary>A rule of the target branch, such as a missing approval, keeps the platform from merging.</summary>
    BlockedByPolicy,

    /// <summary>The source and the target branch have conflicts.</summary>
    Conflict,

    /// <summary>The platform does not accept the vote from the author of the pull request.</summary>
    OwnPullRequest,
}
