// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>The comments that the model prepared in a chat and that a review holds as drafts.</summary>
/// <remarks>
///     A draft that the chat prepared has the identifier of the chat message. Every method works on the context of the caller,
///     so the message changes in the transaction that changes the draft. The chat module implements the interface, because the
///     content and the states of a message belong to the chat.
/// </remarks>
public interface IReviewDraftChatComments
{
    /// <summary>
    ///     Locks the message of a prepared comment until the transaction ends. Returns false when the user has no such message or
    ///     the comment was posted or discarded before.
    /// </summary>
    Task<bool> TryLockOpenAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, Guid clientId, CancellationToken ct);

    /// <summary>Reads the pull request that the prepared comment belongs to, or null when the message holds no comment.</summary>
    Task<PullRequestIdentity?> PullRequestOfAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, CancellationToken ct);

    /// <summary>Removes the lines from a prepared comment on lines, so the conversation shows it as a general comment.</summary>
    Task MakeGeneralAsync(MeisterProPRDbContext db, Guid messageId, Guid userId, CancellationToken ct);

    /// <summary>Stores that the comment was posted. An identifier that belongs to no message changes nothing.</summary>
    Task MarkPostedAsync(MeisterProPRDbContext db, Guid messageId, CancellationToken ct);

    /// <summary>
    ///     Stores that the comments were discarded. A message that has a decision already, or whose draft still exists, keeps its
    ///     state.
    /// </summary>
    Task MarkDiscardedAsync(MeisterProPRDbContext db, IReadOnlyCollection<Guid> messageIds, CancellationToken ct);
}
