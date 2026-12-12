// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Events;

/// <summary>
///     Raised by <c>PrCrawlService</c> when the per-thread state machine detects a
///     <c>resolved → active</c> transition.
/// </summary>
public sealed record ThreadReopenedDomainEvent(
    Guid ClientId,
    string OrganizationUrl,
    string ProjectId,
    string RepositoryId,
    int PullRequestId,
    string ThreadId,
    DateTimeOffset ObservedAt);
