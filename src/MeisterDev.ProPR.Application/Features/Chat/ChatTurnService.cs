// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Extensibility.Execution;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Queues a turn for a message of the user, and stops the active turn of a conversation.</summary>
/// <remarks>
///     <para>
///         A message passes the access checks of <see cref="ChatConversationService.AuthorizeAsync" />, then the checks of
///         the text and the view context, a usable chat model, a chat scope that is not empty, the requested model, the
///         selected agent and skill, and the hard caps of the budget. When the host registers an execution authority, ProPR also asks the authority, and it
///         stores nothing for a held or refused turn. ProPR then stores the message, the turn and its first event in one transaction and hands
///         the turn to the worker of the same instance. The request does not wait for the model.
///     </para>
///     <para>
///         A stop sets the stop flag of the active turn on whichever instance receives the request. When this instance runs
///         the turn, the service also cancels the run at once through <see cref="ChatTurnCancellationRegistry" />.
///     </para>
/// </remarks>
public sealed class ChatTurnService(
    IChatTurnStore turns,
    IChatConversationStore conversations,
    IChatSettingsStore settings,
    ChatAvailabilityService availability,
    ChatDefinitionCatalog definitions,
    ChatBudgetCheck budget,
    ChatTurnQueue queue,
    ChatTurnCancellationRegistry cancellations,
    TimeProvider time,
    IExecutionAdmission? admission = null,
    ChatTelemetry? telemetry = null,
    IUserAccountAuditLog? audit = null)
{
    private const int MaxTabCharacters = 32;
    private const int MaxPathCharacters = 1024;

    /// <summary>Stores a message of the user and queues the turn that answers it.</summary>
    /// <param name="grant">The grant of <see cref="ChatConversationService.AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="message">The message.</param>
    /// <param name="traceParent">The W3C trace context of the request, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatConversationResult<ChatTurnAccepted>> SendAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        ChatMessageDraft message,
        string? traceParent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(message);
        if (ValidateMessage(message.Text, message.ViewContext) is { } invalid)
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(invalid);
        }

        var answer = await availability.GetAsync(grant.Access, ct).ConfigureAwait(false);
        if (!answer.Available)
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(new ChatRefusal(ChatRefusalKind.Conflict, answer.Code, answer.Message!));
        }

        var model = message.ModelId is { } requested
            ? answer.Models.FirstOrDefault(candidate => candidate.Id == requested)
            : answer.Models.FirstOrDefault(candidate => candidate.IsDefault) ?? answer.Models.FirstOrDefault();
        if (model is null)
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(
                new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.ModelNotAllowed, ChatCodes.ModelNotAllowedMessage));
        }

        var (selection, unavailable) = await definitions.SelectAsync(grant.Access.Client, message.AgentId, message.SkillId, ct).ConfigureAwait(false);
        if (selection is null)
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(unavailable!);
        }

        if (await budget.IsExhaustedAsync(grant.ClientId, Guid.NewGuid(), ct).ConfigureAwait(false))
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(
                new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.BudgetExhausted, ChatCodes.BudgetExhaustedMessage));
        }

        var stored = await settings.GetSettingsAsync(grant.ClientId, ct).ConfigureAwait(false);
        var reasoningLevel = stored.Models.FirstOrDefault(row => row.ConfiguredModelId == model.Id && row.ConnectionId == model.ConnectionId)
            ?.ReasoningLevel;
        if (selection.AgentSettings is { ReasoningLevel: { } agentLevel } agent && agent.ConfiguredModelId == model.Id)
        {
            // The level belongs to the model that the agent prefers, so it has no meaning for another model.
            reasoningLevel = agentLevel;
        }

        var turnId = Guid.NewGuid();
        if (await this.AdmitAsync(grant, conversationId, turnId, ct).ConfigureAwait(false) is { } notAdmitted)
        {
            return ChatConversationResult<ChatTurnAccepted>.Refused(notAdmitted);
        }

        var created = await turns.CreateAsync(
                new ChatTurnCreate(
                    turnId,
                    grant.Access.Client.TenantId,
                    grant.ClientId,
                    grant.UserId,
                    conversationId,
                    message.Text!,
                    message.ViewContext,
                    new ChatModelReference(model.ConnectionId, model.Id),
                    model.Name,
                    reasoningLevel,
                    traceParent,
                    selection),
                ct)
            .ConfigureAwait(false);
        switch (created.Outcome)
        {
            case ChatTurnCreateOutcome.Created:
                queue.Enqueue(created.TurnId!.Value);
                return ChatConversationResult<ChatTurnAccepted>.Done(
                    new ChatTurnAccepted(
                        created.TurnId.Value,
                        created.UserMessageId!.Value,
                        ChatTurnAccepted.EventsPath(grant.ClientId, conversationId, created.TurnId.Value)));
            case ChatTurnCreateOutcome.ConversationFull:
                return ChatConversationResult<ChatTurnAccepted>.Refused(
                    new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.ConversationFull, ChatCodes.ConversationFullMessage));
            case ChatTurnCreateOutcome.TurnRunning:
                return ChatConversationResult<ChatTurnAccepted>.Refused(
                    new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.TurnRunning, ChatCodes.TurnRunningMessage));
            default:
                return ChatConversationResult<ChatTurnAccepted>.Refused(ConversationNotFound);
        }
    }

    /// <summary>Stops the active turn of a conversation of the user.</summary>
    /// <param name="grant">The grant of <see cref="ChatConversationService.AuthorizeAsync" />.</param>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stopped turn, a result without a value when the conversation has no active turn, or the refusal.</returns>
    public async Task<ChatConversationResult<ChatTurnStopAccepted>> StopAsync(
        ChatConversationGrant grant,
        Guid conversationId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var stopped = await turns.StopAsync(grant.UserId, grant.ClientId, conversationId, ct).ConfigureAwait(false);
        switch (stopped.Outcome)
        {
            case ChatTurnStopOutcome.ConversationNotFound:
                return ChatConversationResult<ChatTurnStopAccepted>.Refused(ConversationNotFound);
            case ChatTurnStopOutcome.NoActiveTurn:
                return new ChatConversationResult<ChatTurnStopAccepted>(null, null);
            case ChatTurnStopOutcome.StopRequested:
                // The worker of this instance stops at once; a worker of another instance reads the flag at its next renewal.
                cancellations.Cancel(stopped.TurnId!.Value);
                break;
            case ChatTurnStopOutcome.Stopped:
                // The turn was still queued, so no worker reports its end.
                telemetry?.TurnEnded(ChatTurnStatus.Stopped);
                if (stopped.Ended is { } ended)
                {
                    audit?.ChatTurnCompleted(ended);
                }

                break;
        }

        return ChatConversationResult<ChatTurnStopAccepted>.Done(new ChatTurnStopAccepted(stopped.TurnId!.Value));
    }

    // Asks the execution authority. A conversation that cannot take the message is refused before the question, so the
    // authority admits no turn that never starts; the store checks the conditions again under its lock.
    private async Task<ChatRefusal?> AdmitAsync(ChatConversationGrant grant, Guid conversationId, Guid turnId, CancellationToken ct)
    {
        if (admission is not { IsActive: true })
        {
            return null;
        }

        var conversation = await conversations.FindAsync(grant.UserId, grant.ClientId, conversationId, ct).ConfigureAwait(false);
        if (conversation is null)
        {
            return ConversationNotFound;
        }

        if (conversation.RunningTurn is not null)
        {
            return new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.TurnRunning, ChatCodes.TurnRunningMessage);
        }

        if (!conversation.AcceptsTurn)
        {
            return new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.ConversationFull, ChatCodes.ConversationFullMessage);
        }

        var pullRequest = conversation.PullRequest is { } bound
            ? (await conversations.FindIndexedPullRequestsAsync(
                    grant.ClientId,
                    new PullRequestIdentity(bound.Provider, bound.HostBaseUrl, bound.RepositoryId, bound.Number),
                    ct)
                .ConfigureAwait(false)).FirstOrDefault()
            : null;
        var answer = await admission.AdmitChatTurnAsync(turnId, grant.ClientId, ToExecutionPullRequest(pullRequest), ct).ConfigureAwait(false);
        return answer.Outcome switch
        {
            AdmissionOutcome.Allow => null,
            AdmissionOutcome.Refuse => new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.ExecutionRefused, answer.Message!),
            _ => new ChatRefusal(ChatRefusalKind.Held, ChatCodes.AdmissionHeld, answer.Message!, answer.RetryAt!.Value - time.GetUtcNow()),
        };
    }

    private static ChatRefusal ConversationNotFound { get; } = new(
        ChatRefusalKind.NotFound,
        ChatCodes.ConversationNotFound,
        ChatCodes.ConversationNotFoundMessage);

    private static ChatRefusal? ValidateMessage(string? text, ChatViewContext? viewContext)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Invalid("text must hold at least one character that is not white space.");
        }

        if (text.Length > ChatInstallationOptions.MaxMessageCharacters)
        {
            return Invalid($"text holds {text.Length} characters; a message holds at most {ChatInstallationOptions.MaxMessageCharacters}.");
        }

        if (viewContext is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(viewContext.Tab) || viewContext.Tab.Length > MaxTabCharacters)
        {
            return Invalid($"viewContext.tab must hold 1 to {MaxTabCharacters} characters.");
        }

        if (viewContext.Path is { } path && (path.Length == 0 || path.Length > MaxPathCharacters || path.Any(char.IsControl)))
        {
            return Invalid($"viewContext.path must hold 1 to {MaxPathCharacters} characters without control characters.");
        }

        if ((viewContext.StartLine is not null || viewContext.EndLine is not null) && viewContext.Path is null)
        {
            return Invalid("viewContext.startLine and viewContext.endLine need viewContext.path.");
        }

        if (viewContext.StartLine is < 1 || viewContext.EndLine is < 1)
        {
            return Invalid("viewContext.startLine and viewContext.endLine start at 1.");
        }

        return viewContext is { StartLine: { } start, EndLine: { } end } && end < start
            ? Invalid("viewContext.endLine must not lie before viewContext.startLine.")
            : null;
    }

    private static ChatRefusal Invalid(string message) => new(ChatRefusalKind.Invalid, ChatCodes.MessageInvalid, message);

    private static ExecutionPullRequest? ToExecutionPullRequest(ChatIndexedPullRequest? pullRequest) =>
        pullRequest is null
            ? null
            : new ExecutionPullRequest(
                pullRequest.PullRequest.Provider,
                pullRequest.PullRequest.HostBaseUrl,
                pullRequest.Repository.ProviderScopePath,
                pullRequest.Repository.ProviderProjectKey,
                pullRequest.PullRequest.RepositoryId,
                pullRequest.Repository.DisplayPath,
                pullRequest.PullRequest.Number);
}
