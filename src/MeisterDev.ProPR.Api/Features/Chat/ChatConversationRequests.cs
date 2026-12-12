// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>A new conversation.</summary>
/// <param name="Kind"><c>general</c> or <c>pullRequest</c>. Required.</param>
/// <param name="PullRequest">The pull request of a PR chat, with the values of the pull request list. Only for <c>pullRequest</c>.</param>
public sealed record CreateChatConversationRequest(ChatConversationKind? Kind, ChatPullRequestReference? PullRequest);

/// <summary>The new title of a conversation.</summary>
/// <param name="Title">The title, 1 to 200 characters and at most 1,024 UTF-16 code units. Required.</param>
public sealed record RenameChatConversationRequest(string? Title);

/// <summary>The filters and the page of the list of conversations.</summary>
/// <param name="Kind">Only conversations of this kind: <c>general</c> or <c>pullRequest</c>.</param>
/// <param name="Provider">With <c>host</c>, <c>repository</c> and <c>number</c>: only the PR chats of this pull request.</param>
/// <param name="Host">The base address of the host, as the pull request list returns it in <c>hostBaseUrl</c>.</param>
/// <param name="Repository">The provider identifier of the repository, as the pull request list returns it in <c>repositoryId</c>.</param>
/// <param name="Number">The number of the pull request.</param>
/// <param name="Limit">The most conversations of the page, from 1 to 100. Default 50.</param>
/// <param name="Before">The <c>lastMessageAt</c> of the last conversation of the previous page.</param>
/// <param name="BeforeId">
///     The <c>id</c> of the last conversation of the previous page, with <c>before</c>. The page then continues after that
///     conversation, also among conversations whose last messages have the same time. Without it, the page starts with the
///     conversations whose last message lies before <c>before</c>.
/// </param>
/// <param name="Running"><c>true</c> for only conversations with a queued or running turn, <c>false</c> for only those without one.</param>
public sealed record ChatConversationListQuery(
    [property: FromQuery(Name = "kind")] ChatConversationKind? Kind,
    [property: FromQuery(Name = "provider")]
    ScmProvider? Provider,
    [property: FromQuery(Name = "host")] string? Host,
    [property: FromQuery(Name = "repository")]
    string? Repository,
    [property: FromQuery(Name = "number")] int? Number,
    [property: FromQuery(Name = "limit")] int? Limit,
    [property: FromQuery(Name = "before")] DateTimeOffset? Before,
    [property: FromQuery(Name = "beforeId")]
    Guid? BeforeId,
    [property: FromQuery(Name = "running")]
    bool? Running = null)
{
    /// <summary>The pull request of the filter; empty when the query names none of its parts.</summary>
    internal ChatPullRequestReference PullRequest => new(this.Provider, this.Host, this.Repository, this.Number);
}

/// <summary>A message of the user that starts a turn.</summary>
/// <param name="Text">The text, 1 to 16,000 characters. Required.</param>
/// <param name="ModelId">The configured model that answers, as the availability lists it; the default chat model of the client when absent.</param>
/// <param name="ViewContext">The view in which the user wrote the message: the tab and, in the Changes tab, the file and the selected lines.</param>
/// <param name="AgentId">The agent that answers, as the availability lists it; the built-in agent "General" when absent.</param>
/// <param name="SkillId">The skill that the answer follows, as the availability lists it, or absent.</param>
public sealed record SendChatMessageRequest(
    string? Text,
    Guid? ModelId,
    ChatViewContext? ViewContext,
    Guid? AgentId = null,
    Guid? SkillId = null);
