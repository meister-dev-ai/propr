// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The codes with which ProPR refuses a chat request, and the message for each.</summary>
public static class ChatCodes
{
    /// <summary>
    ///     The licensed capability <c>ai-chat</c> is unavailable, because the installation has no license that includes it
    ///     or a platform administrator disabled it. The message comes from the capability.
    /// </summary>
    public const string ChatUnlicensed = "chat_unlicensed";

    /// <summary>The chat policy of the tenant forbids chat.</summary>
    public const string ChatDisabled = "chat_disabled";

    /// <summary>The caller is a platform administrator or a tenant administrator without a membership in the client.</summary>
    public const string MembershipRequired = "membership_required";

    /// <summary>The caller holds the role ClientViewer in the client.</summary>
    public const string ChatRole = "chat_role";

    /// <summary>The client allows no model for chat.</summary>
    public const string NoChatModel = "no_chat_model";

    /// <summary>The requested model is no chat model of the client any more, or its connection lost its verification or permission.</summary>
    public const string ModelNotAllowed = "model_not_allowed";

    /// <summary>The chat scope of the client contains no SCM scope and no ProCursor source.</summary>
    public const string ScopeEmpty = "scope_empty";

    /// <summary>The client does not list the pull request of a PR chat in a repository of the chat scope.</summary>
    public const string PullRequestNotInScope = "pull_request_not_in_scope";

    /// <summary>The conversation does not exist, or it belongs to another user.</summary>
    public const string ConversationNotFound = "conversation_not_found";

    /// <summary>The turn does not exist in the conversation.</summary>
    public const string TurnNotFound = "turn_not_found";

    /// <summary>The conversation holds the maximum number of messages or the maximum amount of text.</summary>
    public const string ConversationFull = "conversation_full";

    /// <summary>A turn of the conversation is queued or running.</summary>
    public const string TurnRunning = "turn_running";

    /// <summary>A hard cap of the budget of the client or the tenant is reached.</summary>
    public const string BudgetExhausted = "budget_exhausted";

    /// <summary>The execution authority holds the turn, so the caller sends the message again later.</summary>
    public const string AdmissionHeld = "admission_held";

    /// <summary>The execution authority refused the turn.</summary>
    public const string ExecutionRefused = "execution_refused";

    /// <summary>The text of a message is empty or too long, the model id is no GUID, or the view context is malformed.</summary>
    public const string MessageInvalid = "message_invalid";

    /// <summary>The provider refused the model call of a turn.</summary>
    public const string ModelRefused = "model_refused";

    /// <summary>The provider of the model of a turn did not answer.</summary>
    public const string ModelUnavailable = "model_unavailable";

    /// <summary>The execution authority stopped the turn.</summary>
    public const string ExecutionStopped = "execution_stopped";

    /// <summary>The turn lost the instance that ran it three times.</summary>
    public const string InstanceLost = "instance_lost";

    /// <summary>The turn failed for a reason that the other codes do not cover.</summary>
    public const string InternalError = "internal_error";

    /// <summary>Another administrator changed the instruction, the skill, the agent or the order after the caller read it.</summary>
    public const string DefinitionChanged = "definition_changed";

    /// <summary>Another instruction, skill or agent of the same tenant or client has the name.</summary>
    public const string DefinitionNameTaken = "definition_name_taken";

    /// <summary>The selected agent is deleted, disabled or switched off for the client, or the license covers no agents.</summary>
    public const string AgentNotAvailable = "agent_not_available";

    /// <summary>The selected skill is deleted, disabled or switched off for the client, or the selected agent does not offer it.</summary>
    public const string SkillNotAvailable = "skill_not_available";

    /// <summary>The instructions, the tools and the message of a turn do not fit into the context of the model.</summary>
    public const string InstructionsTooLong = "instructions_too_long";

    /// <summary>The notice that ProPR left out older tool results or messages, because the conversation exceeds the context of the model.</summary>
    public const string ContextCut = "context_cut";

    /// <summary>The notice that the spend of the month reached a soft cap of the client or the tenant.</summary>
    public const string BudgetSoftCap = "budget_soft_cap";

    /// <summary>The message for <see cref="ChatDisabled" />.</summary>
    public const string ChatDisabledMessage =
        "The tenant of this client does not allow chat. A tenant administrator allows it in the settings of the tenant.";

    /// <summary>The message for <see cref="MembershipRequired" />.</summary>
    public const string MembershipRequiredMessage =
        "Chat needs a membership in this client. A platform administrator or tenant administrator chats only through an own membership.";

    /// <summary>The message for <see cref="ChatRole" />.</summary>
    public const string ChatRoleMessage = "Chat needs the role Client user or Client administrator in this client.";

    /// <summary>The message for <see cref="NoChatModel" />.</summary>
    public const string NoChatModelMessage =
        "This client has no chat model. A client administrator selects chat models in the chat settings of the client.";

    /// <summary>The message for <see cref="PullRequestNotInScope" />.</summary>
    public const string PullRequestNotInScopeMessage =
        "The pull request list of this client does not list the pull request in a repository of the chat scope. A client administrator sets the scope in the chat settings of the client.";

    /// <summary>The message for <see cref="ConversationNotFound" />.</summary>
    public const string ConversationNotFoundMessage = "The conversation does not exist.";

    /// <summary>The message for <see cref="TurnNotFound" />.</summary>
    public const string TurnNotFoundMessage = "The turn does not exist in this conversation.";

    /// <summary>The message for <see cref="ConversationFull" />.</summary>
    public const string ConversationFullMessage =
        "The conversation holds 400 messages or 4 MiB of text, the most that a conversation can hold. Start a new conversation.";

    /// <summary>The message for <see cref="TurnRunning" />.</summary>
    public const string TurnRunningMessage =
        "The conversation has a running answer. Wait for the answer or stop it before you send the next message.";

    /// <summary>The message for <see cref="BudgetExhausted" />.</summary>
    public const string BudgetExhaustedMessage =
        "The monthly budget of this client or its tenant is used up. An administrator raises the budget in the budget settings.";

    /// <summary>The message for <see cref="BudgetSoftCap" />.</summary>
    public const string BudgetSoftCapMessage =
        "The spend of this month reached the soft cap of this client or its tenant. ProPR answers until the spend reaches the hard cap.";

    /// <summary>The message for <see cref="ExecutionStopped" />. The text of the execution authority follows it.</summary>
    public const string ExecutionStoppedMessage = "The execution authority of this installation stopped the answer.";

    /// <summary>The message for <see cref="ModelNotAllowed" /> when a turn fails at its start.</summary>
    public const string ModelNotAllowedMessage =
        "The model of this message is no chat model of the client any more. Select another model and send the message again.";

    /// <summary>The message for <see cref="AgentNotAvailable" />.</summary>
    public const string AgentNotAvailableMessage =
        "The selected agent is not available in this client any more. Select another agent and send the message again.";

    /// <summary>The message for <see cref="SkillNotAvailable" />.</summary>
    public const string SkillNotAvailableMessage =
        "The selected skill is not available in this client or not offered by the selected agent. Select another skill and send the message again.";

    /// <summary>The message for <see cref="InstructionsTooLong" /> without the numbers of the turn.</summary>
    public const string InstructionsTooLongMessage =
        "The instructions and the message are longer than the context of the model. Select a model with a larger context, or ask an administrator to shorten the instructions.";

    /// <summary>The message for <see cref="ContextCut" />.</summary>
    public const string ContextCutMessage =
        "The conversation is longer than the context of the model, so ProPR left out older tool results or messages. Start a new conversation for a new topic.";

    /// <summary>The message for <see cref="ModelRefused" />.</summary>
    public const string ModelRefusedMessage = "The provider of the model refused the call.";

    /// <summary>The message for <see cref="ModelUnavailable" />.</summary>
    public const string ModelUnavailableMessage = "The provider of the model did not answer. Send the message again later.";

    /// <summary>The message for <see cref="InstanceLost" />.</summary>
    public const string InstanceLostMessage =
        "ProPR stopped three times while it answered this message, so it ended the answer. Send the message again.";

    /// <summary>The message for <see cref="InternalError" />.</summary>
    public const string InternalErrorMessage = "ProPR could not answer the message because of an internal error.";

    /// <summary>The message for <see cref="ScopeEmpty" />.</summary>
    public const string ScopeEmptyMessage =
        "The chat scope of this client contains no SCM scope and no ProCursor source. A client administrator sets the scope in the chat settings of the client.";

    /// <summary>The message for <see cref="ChatUnlicensed" /> when the message of the capability is not at hand.</summary>
    public const string ChatUnlicensedMessage = "The license or the capability settings of this installation do not allow the AI chat.";

    /// <summary>The message of a failed turn whose code has no message of its own.</summary>
    public const string TurnFailedMessage = "ProPR could not answer the message.";

    /// <summary>
    ///     Returns the message of a failed turn for its code. A failure that ProPR rebuilds from the row of the turn, after
    ///     the purge deleted the events, carries this message in place of the message of the original event.
    /// </summary>
    /// <param name="code">The code of the failure.</param>
    public static string FailureMessage(string? code) => code switch
    {
        ChatUnlicensed => ChatUnlicensedMessage,
        ChatDisabled => ChatDisabledMessage,
        ChatRole => ChatRoleMessage,
        ModelNotAllowed => ModelNotAllowedMessage,
        BudgetExhausted => BudgetExhaustedMessage,
        ModelRefused => ModelRefusedMessage,
        ModelUnavailable => ModelUnavailableMessage,
        ExecutionStopped => ExecutionStoppedMessage,
        AgentNotAvailable => AgentNotAvailableMessage,
        SkillNotAvailable => SkillNotAvailableMessage,
        InstructionsTooLong => InstructionsTooLongMessage,
        InstanceLost => InstanceLostMessage,
        InternalError => InternalErrorMessage,
        _ => TurnFailedMessage,
    };
}
