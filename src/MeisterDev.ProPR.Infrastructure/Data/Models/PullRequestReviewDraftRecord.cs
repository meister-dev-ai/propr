// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>A comment, a reply or a status change that a user collected for a review of a pull request in a client.</summary>
public sealed class PullRequestReviewDraftRecord : IPullRequestUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid ClientId { get; set; }
    public ScmProvider Provider { get; set; }

    /// <summary>The host without case and without a trailing slash.</summary>
    public string HostBaseUrl { get; set; } = string.Empty;

    /// <summary>The repository identifier without case.</summary>
    public string RepositoryId { get; set; } = string.Empty;

    public int Number { get; set; }
    public PullRequestReviewDraftState State { get; set; }

    /// <summary>The target and the text as JSON, encrypted under a purpose of the user.</summary>
    public string ContentProtected { get; set; } = string.Empty;

    /// <summary>The reservation of the request that posts the draft, or null.</summary>
    public Guid? ClaimId { get; set; }

    /// <summary>When a request reserved the draft, or null.</summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public AppUserRecord? User { get; set; }
    public ClientRecord? Client { get; set; }
}
