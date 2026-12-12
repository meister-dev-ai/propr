// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Services;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;
using TheoryAttribute = Xunit.SkippableTheoryAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Chat;

/// <summary>
///     The conversation store against PostgreSQL: the encryption per user, the limits of a conversation, the purge by the
///     retention period, the cascades from the user, the client and the tenant, and the role filter. Every test works with
///     its own tenant, client and users.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class ChatConversationStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Host = "https://forgejo.example.test";

    private readonly SecretProtectionCodec _codec = new(new EphemeralDataProtectionProvider());
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private NpgsqlConnection _connection = null!;
    private SchemaRowSeeder _seeder = null!;
    private Guid _tenantId;
    private Guid _clientId;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._connection = new NpgsqlConnection(fixture.ConnectionString);
        await this._connection.OpenAsync();
        this._seeder = new SchemaRowSeeder(this._connection);
        this._tenantId = await this.TenantAsync();
        this._clientId = await this.ClientAsync(this._tenantId);
        this._userId = await this.UserAsync(this._clientId, ClientRole.ClientUser);
    }

    public async Task DisposeAsync()
    {
        if (this._connection is not null)
        {
            await this._connection.DisposeAsync();
        }
    }

    // The columns hold the values encrypted under the purpose of the owner. Another purpose cannot decrypt them, so the
    // conversations of one user stay closed to a protector of another user.
    [Fact]
    public async Task TitlesAndMessagesAreStoredEncryptedUnderThePurposeOfTheUser()
    {
        const string Message = "Why does checkout fail for the coupon SPRING-42?";
        var conversation = await this.Store().CreateAsync(this.General());
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, Message);
        await this.Store().RenameAsync(this._userId, this._clientId, conversation.Id, "Coupon SPRING-42");

        var title = await this.ScalarAsync<string>($"SELECT title_protected FROM chat_conversations WHERE id = '{conversation.Id}'");
        var content = await this.ScalarAsync<string>($"SELECT content_protected FROM chat_messages WHERE conversation_id = '{conversation.Id}'");
        Assert.StartsWith("mpr-protected:v1:", title, StringComparison.Ordinal);
        Assert.StartsWith("mpr-protected:v1:", content, StringComparison.Ordinal);
        Assert.DoesNotContain("SPRING-42", title, StringComparison.Ordinal);
        Assert.DoesNotContain("SPRING-42", content, StringComparison.Ordinal);
        Assert.Equal("Coupon SPRING-42", this._codec.Unprotect(title, ChatConversationProtection.Purpose(this._userId)));
        Assert.Throws<CryptographicException>(() => this._codec.Unprotect(title, ChatConversationProtection.Purpose(Guid.NewGuid())));
        Assert.Throws<CryptographicException>(() => this._codec.Unprotect(content, ChatConversationProtection.Purpose(Guid.NewGuid())));

        var stored = await this.Store().GetAsync(this._userId, this._clientId, conversation.Id);
        Assert.Equal("Coupon SPRING-42", stored!.Conversation.Title);
        Assert.Equal(Message, Assert.Single(stored.Messages).Content.Text);
    }

    // The draft in the review has the identifier of the message. What the user does with the draft is the state of the comment.
    [Fact]
    public async Task APreparedCommentFollowsItsDraftInTheReview()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var posted = await this.PreparedCommentAsync(conversation.Id);
        var removed = await this.PreparedCommentAsync(conversation.Id);
        var discarded = await this.PreparedCommentAsync(conversation.Id);
        var open = await this.PreparedCommentAsync(conversation.Id);
        var drafts = new PullRequestReviewDraftStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var review = new PullRequestReviewKey(this._userId, this._clientId, new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 1));
        var comment = new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Changed by the user.");

        var added = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => drafts.AddFromChatAsync(review, posted, comment, default)));
        Assert.NotNull(await drafts.AddFromChatAsync(review, removed, comment, default));
        Assert.Equal(posted, Assert.Single(added, draft => draft is not null)!.Id);
        Assert.Equal(
            [ChatPreparedCommentState.InReview, ChatPreparedCommentState.InReview, ChatPreparedCommentState.Open, ChatPreparedCommentState.Open],
            await this.CommentStatesAsync(conversation.Id));

        // Only a comment that waits for a decision can be discarded in the chat.
        Assert.Equal(ChatPreparedCommentState.InReview, await this.Store().DiscardCommentAsync(this._userId, this._clientId, conversation.Id, posted));
        Assert.Equal(ChatPreparedCommentState.Discarded, await this.Store().DiscardCommentAsync(this._userId, this._clientId, conversation.Id, discarded));
        await drafts.CompleteAsync((await drafts.ClaimAsync(review, posted, false, default))!, default);
        Assert.Equal(1, await drafts.RemoveAsync(review, removed, default));

        Assert.Equal(
            [ChatPreparedCommentState.Posted, ChatPreparedCommentState.Discarded, ChatPreparedCommentState.Discarded, ChatPreparedCommentState.Open],
            await this.CommentStatesAsync(conversation.Id));
        Assert.All(
            await Task.WhenAll(new[] { posted, removed, discarded }.Select(message => drafts.AddFromChatAsync(review, message, comment, default))),
            Assert.Null);

        // A comment of the user changes no message, and another user reaches neither the comment nor its message.
        await drafts.AddAsync(review, comment, default);
        Assert.Equal(1, await drafts.RemoveAsync(review, null, default));
        var other = await this.UserAsync(this._clientId, ClientRole.ClientUser);
        Assert.Null(await drafts.AddFromChatAsync(review with { UserId = other }, open, comment, default));
        Assert.Null(await this.Store().DiscardCommentAsync(other, this._clientId, conversation.Id, open));

        // The result of another tool holds no comment.
        var second = await this.Store().CreateAsync(this.General());
        var read = await this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            second.Id,
            new ChatMessageAppend(
                null, ChatMessageRole.Tool, ChatMessageStatus.Completed,
                new ChatMessageContent(ToolResult: new ChatToolResult("1", "get_pull_request", "Data", "Read"))));
        Assert.Null(await this.Store().DiscardCommentAsync(this._userId, this._clientId, second.Id, read.Message!.Id));
        Assert.Null(
            await drafts.AddFromChatAsync(review with { Identity = new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 2) }, open, comment, default));
        Assert.Equal(ChatPreparedCommentState.Open, (await this.CommentStatesAsync(conversation.Id))[^1]);
        Assert.Equal(ChatPreparedCommentState.Posted, await this.Store().DiscardCommentAsync(this._userId, this._clientId, conversation.Id, posted));
    }

    // Both requests start at the same time, and only one of them decides.
    [Fact]
    public async Task ACommentIsEitherDiscardedOrInTheReview()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var drafts = new PullRequestReviewDraftStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var review = new PullRequestReviewKey(this._userId, this._clientId, new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 1));
        for (var round = 0; round < 20; round++)
        {
            var message = await this.PreparedCommentAsync(conversation.Id);
            var adding = drafts.AddFromChatAsync(review, message, new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Text"), default);
            var state = await this.Store().DiscardCommentAsync(this._userId, this._clientId, conversation.Id, message);

            Assert.Equal(await adding is null ? ChatPreparedCommentState.Discarded : ChatPreparedCommentState.InReview, state);
            Assert.Equal(state, (await this.CommentStatesAsync(conversation.Id))[^1]);
        }
    }

    // The user can make a comment on lines a general one when they add it or later in the review.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommentThatBecameGeneralShowsNoLinesAnyMore(bool whenAdded)
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var anchor = new PullRequestLineCommentRequest("r1", "src/cart.ts", PullRequestDiffSide.New, 12);
        var onLine = new PullRequestReviewDraftContent(PullRequestCommentAction.PostLine, "Text", Anchor: anchor);
        var message = await this.PreparedCommentAsync(conversation.Id, onLine);
        var drafts = new PullRequestReviewDraftStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var review = new PullRequestReviewKey(this._userId, this._clientId, new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 1));
        var general = new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Changed by the user.");

        var added = (await drafts.AddFromChatAsync(review, message, whenAdded ? general : onLine, default))!;
        if (!whenAdded)
        {
            Assert.Equal(anchor, (await this.PreparedContentAsync(conversation.Id)).Anchor);
            Assert.True(await drafts.UpdateAsync(review, added, general, default));
        }

        Assert.Equal(new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Text"), await this.PreparedContentAsync(conversation.Id));
    }

    // The conversation can outlive the draft, and the comment must not wait for a decision again.
    [Fact]
    public async Task ACommentWhoseDraftThePurgeDeletesIsDiscarded()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var message = await this.PreparedCommentAsync(conversation.Id, number: 99);
        var drafts = new PullRequestReviewDraftStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var review = new PullRequestReviewKey(this._userId, this._clientId, new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 99));
        Assert.NotNull(await drafts.AddFromChatAsync(review, message, new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Text"), default));

        Assert.True(await drafts.PurgeAsync(DateTimeOffset.UtcNow.AddDays(1), default) >= 1);

        Assert.Equal([ChatPreparedCommentState.Discarded], await this.CommentStatesAsync(conversation.Id));
    }

    // The first message of the user gives the title, and the usage of each answer adds to the totals of the conversation.
    [Fact]
    public async Task AnAppendGivesTheTitleAndAddsTheUsageToTheConversation()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var model = new ChatModelReference(Guid.NewGuid(), Guid.NewGuid());
        var turn = Guid.NewGuid();
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, "Summarize   the\nopen pull requests of the shop", turn);
        await this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            conversation.Id,
            new ChatMessageAppend(
                turn, ChatMessageRole.Assistant, ChatMessageStatus.Completed, new ChatMessageContent("Three are open."),
                new ChatMessageUsage(model, 120, 30, 0.004m)));
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, "And the closed ones?");
        await this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            conversation.Id,
            new ChatMessageAppend(
                null, ChatMessageRole.Assistant, ChatMessageStatus.Failed, new ChatMessageContent(),
                new ChatMessageUsage(model, 80, 0, null), "model_error"));

        var stored = await this.Store().GetAsync(this._userId, this._clientId, conversation.Id);

        Assert.Equal("Summarize the open pull requests of the shop", stored!.Conversation.Title);
        Assert.Equal(4, stored.Conversation.MessageCount);
        Assert.Equal(200, stored.Conversation.InputTokens);
        Assert.Equal(30, stored.Conversation.OutputTokens);
        Assert.Equal(0.004m, stored.Conversation.EstimatedCostUsd);
        Assert.Equal(model, stored.Conversation.LastModel);
        Assert.Equal(new[] { 1, 2, 3, 4 }, stored.Messages.Select(message => message.Sequence));
        Assert.Equal("model_error", stored.Messages[3].ErrorCode);
        Assert.Equal(ChatMessageStatus.Failed, stored.Messages[3].Status);
    }

    // A conversation with 400 messages or 4 MiB of text accepts no new turn, and the answer of a turn that it accepted
    // is still stored.
    [Fact]
    public async Task AFullConversationAcceptsNoNewTurnAndKeepsTheRunningTurnComplete()
    {
        var byMessages = await this.Store().CreateAsync(this.General());
        var byText = await this.Store().CreateAsync(this.General());
        await this.ExecuteAsync($"UPDATE chat_conversations SET message_count = 400 WHERE id = '{byMessages.Id}'");
        await this.ExecuteAsync($"UPDATE chat_conversations SET content_chars = {4L * 1024 * 1024} WHERE id = '{byText.Id}'");

        var refusedByMessages = await this.AppendAsync(byMessages.Id, ChatMessageRole.User, "One more question");
        var refusedByText = await this.AppendAsync(byText.Id, ChatMessageRole.User, "One more question");
        var answer = await this.AppendAsync(byMessages.Id, ChatMessageRole.Assistant, "The answer of the running turn");

        Assert.Equal(ChatMessageAppendOutcome.ConversationFull, refusedByMessages.Outcome);
        Assert.Equal(ChatMessageAppendOutcome.ConversationFull, refusedByText.Outcome);
        Assert.Equal(ChatMessageAppendOutcome.Appended, answer.Outcome);
        Assert.Equal(401, answer.Message!.Sequence);
        Assert.Equal(1, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{byMessages.Id}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{byText.Id}'"));

        // A conversation one message and one character below the limits accepts the turn.
        var below = await this.Store().CreateAsync(this.General());
        await this.ExecuteAsync($"UPDATE chat_conversations SET message_count = 399, content_chars = {4L * 1024 * 1024 - 1} WHERE id = '{below.Id}'");
        Assert.Equal(ChatMessageAppendOutcome.Appended, (await this.AppendAsync(below.Id, ChatMessageRole.User, "Last question")).Outcome);
    }

    // Two appends to one conversation at the same time lock its row one after the other, so they get consecutive
    // positions and the count of the conversation counts both.
    [Fact]
    public async Task ConcurrentAppendsGetConsecutivePositions()
    {
        var conversation = await this.Store().CreateAsync(this.General());

        var appends = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(index =>
                this.AppendAsync(conversation.Id, ChatMessageRole.Assistant, $"Part {index}")));

        Assert.All(appends, append => Assert.Equal(ChatMessageAppendOutcome.Appended, append.Outcome));
        Assert.Equal(Enumerable.Range(1, 8), appends.Select(append => append.Message!.Sequence).Order());
        Assert.Equal(8, await this.CountAsync($"SELECT message_count::bigint FROM chat_conversations WHERE id = '{conversation.Id}'"));
    }

    [Fact]
    public async Task AnotherUserFindsNoConversationAndCannotAppendToIt()
    {
        var other = await this.UserAsync(this._clientId, ClientRole.ClientUser);
        var conversation = await this.Store().CreateAsync(this.General());

        Assert.Null(await this.Store().GetAsync(other, this._clientId, conversation.Id));
        Assert.Empty(await this.Store().ListAsync(other, this._clientId, Query()));
        Assert.Null(await this.Store().RenameAsync(other, this._clientId, conversation.Id, "Taken"));
        Assert.False(await this.Store().DeleteAsync(other, this._clientId, conversation.Id));
        var append = await this.Store().AppendMessageAsync(
            other,
            this._clientId,
            conversation.Id,
            new ChatMessageAppend(null, ChatMessageRole.User, ChatMessageStatus.Completed, new ChatMessageContent("Hello")));
        Assert.Equal(ChatMessageAppendOutcome.ConversationNotFound, append.Outcome);
        Assert.NotNull(await this.Store().GetAsync(this._userId, this._clientId, conversation.Id));
    }

    // The conversations stay stored while the user holds the role Client viewer, and they come back with the role
    // Client user.
    [Fact]
    public async Task AUserWhoLostTheChatRoleFindsNoConversation()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        await this.ExecuteAsync($"UPDATE user_client_roles SET role = 'ClientViewer' WHERE user_id = '{this._userId}'");

        Assert.Empty(await this.Store().ListAsync(this._userId, this._clientId, Query()));
        Assert.Null(await this.Store().GetAsync(this._userId, this._clientId, conversation.Id));
        Assert.Null(await this.Store().RenameAsync(this._userId, this._clientId, conversation.Id, "Renamed"));
        Assert.False(await this.Store().DeleteAsync(this._userId, this._clientId, conversation.Id));

        await this.ExecuteAsync($"UPDATE user_client_roles SET role = 'ClientAdministrator' WHERE user_id = '{this._userId}'");
        Assert.Equal(conversation.Id, Assert.Single(await this.Store().ListAsync(this._userId, this._clientId, Query())).Id);
    }

    [Fact]
    public async Task ADeletionRemovesTheConversationWithItsMessages()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, "Hello");

        Assert.True(await this.Store().DeleteAsync(this._userId, this._clientId, conversation.Id));

        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{conversation.Id}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{conversation.Id}'"));
        Assert.False(await this.Store().DeleteAsync(this._userId, this._clientId, conversation.Id));
    }

    [Fact]
    public async Task TheListFiltersByKindAndPullRequestAndPagesByTheLastMessage()
    {
        var general = await this.Store().CreateAsync(this.General());
        var shop = await this.Store().CreateAsync(this.PrChat("Acme/Shop", 1, Host + "/"));
        var billing = await this.Store().CreateAsync(this.PrChat("acme/billing", 1, Host));
        await this.LastMessageAsync(general.Id, TimeSpan.FromMinutes(30));
        await this.LastMessageAsync(shop.Id, TimeSpan.FromMinutes(20));
        await this.LastMessageAsync(billing.Id, TimeSpan.FromMinutes(10));

        var all = await this.Store().ListAsync(this._userId, this._clientId, Query());
        var pullRequests = await this.Store().ListAsync(this._userId, this._clientId, Query(ChatConversationKind.PullRequest));
        var ofShop = await this.Store().ListAsync(
            this._userId,
            this._clientId,
            Query(pullRequest: new PullRequestIdentity(ScmProvider.Forgejo, "https://FORGEJO.example.test", "acme/shop", 1)));
        var firstPage = await this.Store().ListAsync(this._userId, this._clientId, Query(limit: 2));
        var secondPage = await this.Store().ListAsync(
            this._userId,
            this._clientId,
            Query(limit: 2, before: new ChatConversationCursor(firstPage[^1].LastMessageAt, firstPage[^1].Id)));
        var beforeTheTime = await this.Store().ListAsync(
            this._userId,
            this._clientId,
            Query(before: new ChatConversationCursor(firstPage[^1].LastMessageAt, null)));

        Assert.Equal(new[] { billing.Id, shop.Id, general.Id }, all.Select(conversation => conversation.Id));
        Assert.Equal(new[] { billing.Id, shop.Id }, pullRequests.Select(conversation => conversation.Id));
        Assert.Equal(shop.Id, Assert.Single(ofShop).Id);
        Assert.Equal(new[] { billing.Id, shop.Id }, firstPage.Select(conversation => conversation.Id));
        Assert.Equal(general.Id, Assert.Single(secondPage).Id);
        Assert.Equal(general.Id, Assert.Single(beforeTheTime).Id);
    }

    // A page boundary inside a group of conversations whose last messages have the same time skips none of them and
    // repeats none, because the cursor carries the identifier of the last conversation of a page next to its time.
    [Fact]
    public async Task ThePagesContinueInsideAGroupOfConversationsWithTheSameLastMessageTime()
    {
        var created = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            created.Add((await this.Store().CreateAsync(this.General())).Id);
        }

        await this.ExecuteAsync(
            $"UPDATE chat_conversations SET last_message_at = timestamptz '2026-12-01 10:00:00.123456+00' WHERE client_id = '{this._clientId}'");

        var reached = new List<Guid>();
        ChatConversationCursor? cursor = null;
        for (var page = 0; page < created.Count; page++)
        {
            var items = await this.Store().ListAsync(this._userId, this._clientId, Query(limit: 2, before: cursor));
            if (items.Count == 0)
            {
                break;
            }

            reached.AddRange(items.Select(conversation => conversation.Id));
            cursor = new ChatConversationCursor(items[^1].LastMessageAt, items[^1].Id);
        }

        Assert.Equal(5, reached.Count);
        Assert.Equal(created.Order(), reached.Order());
        Assert.Equal(reached.OrderDescending(), reached);
    }

    // The store keeps its context across calls, so it tracks the conversation of its first append. Another store appends
    // in between, and the third append reads the locked row with the count that the other store wrote.
    [Fact]
    public async Task AnAppendReadsTheCurrentRowAlsoWhenTheStoreTracksTheConversation()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var first = this.Store();
        await AppendWithAsync(first, "First");
        await AppendWithAsync(this.Store(), "Second");

        var third = await AppendWithAsync(first, "Third");

        Assert.Equal(ChatMessageAppendOutcome.Appended, third.Outcome);
        Assert.Equal(3, third.Message!.Sequence);
        Assert.Equal(3, await this.CountAsync($"SELECT message_count::bigint FROM chat_conversations WHERE id = '{conversation.Id}'"));

        Task<ChatMessageAppendResult> AppendWithAsync(ChatConversationStore store, string text) =>
            store.AppendMessageAsync(
                this._userId,
                this._clientId,
                conversation.Id,
                new ChatMessageAppend(null, ChatMessageRole.Assistant, ChatMessageStatus.Completed, new ChatMessageContent(text)));
    }

    // The store tracks the conversation that it created. Another store appends a message in between, and the rename returns
    // the conversation with the count, the time and the title that the other store wrote.
    [Fact]
    public async Task ARenameReturnsTheStoredValuesAlsoWhenTheStoreTracksTheConversation()
    {
        var first = this.Store();
        var conversation = await first.CreateAsync(this.General());
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, "Which builds failed?");

        var renamed = await first.RenameAsync(this._userId, this._clientId, conversation.Id, "Failed builds");

        var stored = await this.Store().GetAsync(this._userId, this._clientId, conversation.Id);
        Assert.Equal(stored!.Conversation, renamed);
        Assert.Equal(1, renamed!.MessageCount);
        Assert.Equal("Failed builds", renamed.Title);
    }

    // The limit of a conversation counts the characters of the content, so a text with characters outside ASCII counts
    // as many characters as it holds, although the stored JSON writes each of them as an escape sequence.
    [Fact]
    public async Task TheTextOfAConversationCountsTheCharactersOfTheContent()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var text = new string('ä', 1000);
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, text);
        await this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            conversation.Id,
            new ChatMessageAppend(
                null, ChatMessageRole.Tool, ChatMessageStatus.Completed,
                new ChatMessageContent(ToolResult: new ChatToolResult("c1", "read_file", "Grüße", "Read a.txt"))));

        // The tool message counts its call identifier, its tool name, its result and its summary: 2 + 9 + 5 + 10.
        Assert.Equal(
            "1000,26",
            await this.ScalarAsync<string>(
                $"SELECT string_agg(content_chars::text, ',' ORDER BY sequence) FROM chat_messages WHERE conversation_id = '{conversation.Id}'"));
        Assert.Equal(1026, await this.CountAsync($"SELECT content_chars FROM chat_conversations WHERE id = '{conversation.Id}'"));
    }

    // A cost below a millionth of a dollar keeps its value, and the costs of the answers add up in the conversation.
    [Fact]
    public async Task ASmallCostKeepsItsEightDecimals()
    {
        var conversation = await this.Store().CreateAsync(this.General());
        var model = new ChatModelReference(Guid.NewGuid(), Guid.NewGuid());
        for (var index = 0; index < 2; index++)
        {
            await this.Store().AppendMessageAsync(
                this._userId,
                this._clientId,
                conversation.Id,
                new ChatMessageAppend(
                    null, ChatMessageRole.Assistant, ChatMessageStatus.Completed, new ChatMessageContent("Short."),
                    new ChatMessageUsage(model, 1, 1, 0.00000004m)));
        }

        var stored = await this.Store().GetAsync(this._userId, this._clientId, conversation.Id);

        Assert.Equal(0.00000008m, stored!.Conversation.EstimatedCostUsd);
        Assert.All(stored.Messages, message => Assert.Equal(0.00000004m, message.Usage!.EstimatedCostUsd));
    }

    // The source lists the host with a trailing slash and the repository in other case. Another client lists the same
    // pull request, and the store returns only the source of the client.
    [Fact]
    public async Task TheIndexLookupComparesWithoutCaseAndTrailingSlashWithinTheClient()
    {
        var connection = await this.ScmConnectionAsync(this._clientId);
        var source = await this.IndexSourceAsync(this._clientId, connection, Host + "/", "Acme/Shop", 1);
        var otherClient = await this.ClientAsync(this._tenantId);
        await this.IndexSourceAsync(otherClient, await this.ScmConnectionAsync(otherClient), Host, "acme/shop", 1);

        var found = await this.Store().FindIndexedPullRequestsAsync(
            this._clientId,
            new PullRequestIdentity(ScmProvider.Forgejo, "https://Forgejo.example.test", "acme/shop", 1));
        var otherNumber = await this.Store().FindIndexedPullRequestsAsync(
            this._clientId,
            new PullRequestIdentity(ScmProvider.Forgejo, Host, "acme/shop", 2));

        var indexed = Assert.Single(found);
        Assert.Equal(connection, indexed.ConnectionId);
        Assert.Equal(new ChatPullRequest(ScmProvider.Forgejo, Host + "/", "Acme/Shop", 1), indexed.PullRequest);
        Assert.Equal("Acme/Shop", indexed.Repository.RepositoryId);
        Assert.Empty(otherNumber);
        Assert.NotEqual(Guid.Empty, source);
    }

    // The tenant sets 7 days, and a second tenant sets none, so the installation value of 30 days applies to it. The
    // second tenant holds more expired conversations than one batch.
    [Fact]
    public async Task ThePurgeDeletesByTheRetentionOfTheTenantOrOfTheInstallation()
    {
        var now = DateTimeOffset.UtcNow;
        await this.ExecuteAsync($"UPDATE tenants SET chat_retention_days = 7 WHERE id = '{this._tenantId}'");
        var expiredByTenant = await this.Store().CreateAsync(this.General());
        var keptByTenant = await this.Store().CreateAsync(this.General());
        await this.AppendAsync(expiredByTenant.Id, ChatMessageRole.User, "Old question");
        await this.LastMessageAsync(expiredByTenant.Id, TimeSpan.FromDays(8));
        await this.LastMessageAsync(keptByTenant.Id, TimeSpan.FromDays(6));

        var otherTenant = await this.TenantAsync();
        var otherClient = await this.ClientAsync(otherTenant);
        var otherUser = await this.UserAsync(otherClient, ClientRole.ClientUser);
        var keptByInstallation = await this.Store().CreateAsync(
            new ChatConversationCreate(otherTenant, otherClient, otherUser, ChatConversationKind.General, null));
        await this.LastMessageAsync(keptByInstallation.Id, TimeSpan.FromDays(29));
        await this.ExecuteAsync(
            $"""
             INSERT INTO chat_conversations (id, tenant_id, client_id, user_id, kind, created_at, last_message_at,
                                             message_count, content_chars, input_tokens, output_tokens)
             SELECT gen_random_uuid(), '{otherTenant}', '{otherClient}', '{otherUser}', 'general', now() - interval '40 days',
                    now() - interval '31 days', 0, 0, 0, 0
             FROM generate_series(1, 501)
             """);

        var deleted = await this.Store().PurgeExpiredAsync(now, installationRetentionDays: 30);

        Assert.True(deleted >= 502);
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{expiredByTenant.Id}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{expiredByTenant.Id}'"));
        Assert.Equal(1, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{keptByTenant.Id}'"));
        Assert.Equal(
            new[] { keptByInstallation.Id },
            (await this.Store().ListAsync(otherUser, otherClient, Query())).Select(conversation => conversation.Id));
    }

    // A deleted user, client or tenant takes its conversations and their messages along. The clients of a tenant restrict
    // its deletion, so the tenant case deletes them first, as the deletion of a tenant does.
    [Theory]
    [InlineData("app_users")]
    [InlineData("clients")]
    [InlineData("tenants")]
    public async Task DeletingTheUserTheClientOrTheTenantDeletesTheConversations(string table)
    {
        var conversation = await this.Store().CreateAsync(this.General());
        await this.AppendAsync(conversation.Id, ChatMessageRole.User, "Hello");
        var id = table switch
        {
            "app_users" => this._userId,
            "clients" => this._clientId,
            _ => this._tenantId,
        };
        if (table == "tenants")
        {
            await this.ExecuteAsync($"DELETE FROM clients WHERE tenant_id = '{id}'");
        }

        await this.ExecuteAsync($"DELETE FROM {table} WHERE id = '{id}'");

        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{conversation.Id}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{conversation.Id}'"));
    }

    private static ChatConversationQuery Query(
        ChatConversationKind? kind = null,
        PullRequestIdentity? pullRequest = null,
        int limit = 50,
        ChatConversationCursor? before = null) =>
        new(kind, pullRequest, limit, before);

    private ChatConversationCreate General() => new(this._tenantId, this._clientId, this._userId, ChatConversationKind.General, null);

    private ChatConversationCreate PrChat(string repository, int number, string host) =>
        new(
            this._tenantId,
            this._clientId,
            this._userId,
            ChatConversationKind.PullRequest,
            new ChatPullRequest(ScmProvider.Forgejo, host, repository, number));

    private Task<ChatMessageAppendResult> AppendAsync(Guid conversationId, ChatMessageRole role, string text, Guid? turnId = null) =>
        this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            conversationId,
            new ChatMessageAppend(turnId, role, ChatMessageStatus.Completed, new ChatMessageContent(text)));

    private ChatConversationStore Store() => new(new MeisterProPRDbContext(this._dbOptions), this._codec);

    private async Task<Guid> PreparedCommentAsync(Guid conversationId, PullRequestReviewDraftContent? content = null, int number = 1)
    {
        var comment = new ChatPreparedComment(
            new ChatPullRequest(ScmProvider.Forgejo, Host, "17", number), "acme/shop",
            content ?? new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Text"));
        var appended = await this.Store().AppendMessageAsync(
            this._userId,
            this._clientId,
            conversationId,
            new ChatMessageAppend(
                null, ChatMessageRole.Tool, ChatMessageStatus.Completed,
                new ChatMessageContent(ToolResult: new ChatToolResult("1", "draft_pull_request_comment", "Prepared", "Prepared", Comment: comment))));
        return appended.Message!.Id;
    }

    private async Task<PullRequestReviewDraftContent> PreparedContentAsync(Guid conversationId) =>
        Assert.Single((await this.Store().GetAsync(this._userId, this._clientId, conversationId))!.Messages).Content.ToolResult!.Comment!.Content;

    private async Task<IReadOnlyList<ChatPreparedCommentState>> CommentStatesAsync(Guid conversationId)
    {
        var stored = await this.Store().GetAsync(this._userId, this._clientId, conversationId);
        Assert.All(stored!.Messages, message => Assert.Equal("Text", message.Content.ToolResult!.Comment!.Content.Text));
        return [.. stored.Messages.Select(message => message.CommentState)];
    }

    private Task LastMessageAsync(Guid conversationId, TimeSpan age) =>
        this.ExecuteAsync($"UPDATE chat_conversations SET last_message_at = now() - interval '{(long)age.TotalSeconds} seconds' WHERE id = '{conversationId}'");

    private async Task<Guid> TenantAsync() =>
        (Guid)(await this._seeder.InsertAsync(
            "tenants",
            new Dictionary<string, object> { ["slug"] = $"chat-{Guid.NewGuid():N}", ["display_name"] = "Chat tenant" }))!;

    private async Task<Guid> ClientAsync(Guid tenantId) =>
        (Guid)(await this._seeder.InsertAsync(
            "clients",
            new Dictionary<string, object> { ["tenant_id"] = tenantId, ["display_name"] = "Acme" }))!;

    private async Task<Guid> UserAsync(Guid clientId, ClientRole role)
    {
        var userId = (Guid)(await this._seeder.InsertAsync(
            "app_users",
            new Dictionary<string, object> { ["username"] = $"chat-{Guid.NewGuid():N}" }))!;
        await this._seeder.InsertAsync(
            "user_client_roles",
            new Dictionary<string, object> { ["user_id"] = userId, ["client_id"] = clientId, ["role"] = role.ToString() });
        return userId;
    }

    private async Task<Guid> ScmConnectionAsync(Guid clientId) =>
        (Guid)(await this._seeder.InsertAsync("client_scm_connections", new Dictionary<string, object> { ["client_id"] = clientId }))!;

    private async Task<Guid> IndexSourceAsync(Guid clientId, Guid connectionId, string host, string repository, int number)
    {
        var source = (Guid)(await this._seeder.InsertAsync(
            "pull_request_index_sources",
            new Dictionary<string, object>
            {
                ["client_id"] = clientId,
                ["connection_id"] = connectionId,
                ["provider"] = (int)ScmProvider.Forgejo,
                ["host_base_url"] = host,
                ["provider_scope_path"] = "acme",
                ["provider_project_key"] = "acme",
                ["repository_id"] = repository,
                ["display_path"] = repository,
            }))!;
        await this._seeder.InsertAsync(
            "pull_request_index_entries",
            new Dictionary<string, object> { ["source_id"] = source, ["number"] = number });
        return source;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountAsync(string sql) => await this.ScalarAsync<long>(sql);

    private sealed class Contexts(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
