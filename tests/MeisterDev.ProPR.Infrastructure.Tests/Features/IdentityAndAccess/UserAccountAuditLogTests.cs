// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.IdentityAndAccess;

public sealed class UserAccountAuditLogTests
{
    [Theory]
    [InlineData("c345ffcd-844a-4dd7-a677-25bc1774d052")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void ProvisionedUserCreated_LogsAccountIdentifiersWithoutPrivateIdentityFields(string actorId)
    {
        var actorUserId = Guid.Parse(actorId);
        var userId = Guid.NewGuid();
        const string issuer = "https://identity.example.test/realms/customers";
        var logger = new CapturingLogger();
        var auditLog = new UserAccountAuditLog(logger);

        auditLog.ProvisionedUserCreated(actorUserId, userId, issuer);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Equal("user.provisioned", entry.Properties["AuditEvent"]);
        Assert.Equal(actorUserId, entry.Properties["ActorUserId"]);
        Assert.Equal(userId, entry.Properties["TargetUserId"]);
        Assert.Equal(issuer, entry.Properties["Issuer"]);
        Assert.Equal(
            ["ActorUserId", "AuditEvent", "Issuer", "TargetUserId", "{OriginalFormat}"],
            entry.Properties.Keys.Order(StringComparer.Ordinal));
        Assert.Equal($"user.provisioned actor={actorUserId} target={userId} issuer={issuer}", entry.Message);
    }

    [Fact]
    public void PullRequestCommentEditedAndDeleted_LogTheCommentWithoutItsText()
    {
        var audit = CommentAudit();
        var logger = new CapturingLogger();
        var auditLog = new UserAccountAuditLog(logger);

        auditLog.PullRequestCommentEdited(audit);
        auditLog.PullRequestCommentDeleted(audit);

        Assert.Equal(["user.scm_comment_edited", "user.scm_comment_deleted"], logger.Entries.Select(entry => entry.Properties["AuditEvent"]));
        foreach (var entry in logger.Entries)
        {
            Assert.Equal(audit.UserId, entry.Properties["TargetUserId"]);
            Assert.Equal(audit.CredentialId, entry.Properties["CredentialId"]);
            Assert.Equal("file:src/cart.ts:5:77", entry.Properties["ProviderThreadId"]);
            Assert.Equal("77", entry.Properties["CommentId"]);
            Assert.Equal("written", entry.Properties["Outcome"]);
            Assert.Null(entry.Properties["ThreadStatus"]);
        }
    }

    [Fact]
    public void PullRequestCommentRefused_LogsTheCommentOfTheRequest()
    {
        var logger = new CapturingLogger();
        var auditLog = new UserAccountAuditLog(logger);

        auditLog.PullRequestCommentRefused(CommentAudit(), "delete", "not_own_comment");

        var entry = Assert.Single(logger.Entries);
        Assert.Equal("user.scm_comment_refused", entry.Properties["AuditEvent"]);
        Assert.Equal("77", entry.Properties["CommentId"]);
        Assert.Equal("delete", entry.Properties["Action"]);
        Assert.Equal("not_own_comment", entry.Properties["Refusal"]);
    }

    [Fact]
    public void PullRequestVotedAndActionRefused_LogTheVoteAndTheHeadWithoutAText()
    {
        var audit = new PullRequestActionAudit(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Forgejo", "https://git.example.com", "acme/shop", 42);
        var logger = new CapturingLogger();
        var auditLog = new UserAccountAuditLog(logger);

        auditLog.PullRequestVoted(audit, "requestChanges", "2222222222222222222222222222222222222222");
        auditLog.PullRequestActionRefused(audit, "vote", "revision_changed");

        Assert.Equal(["user.scm_pull_request_voted", "user.scm_pull_request_action_refused"], logger.Entries.Select(entry => entry.Properties["AuditEvent"]));
        var voted = logger.Entries[0];
        Assert.Equal(audit.CredentialId, voted.Properties["CredentialId"]);
        Assert.Equal(42, voted.Properties["PullRequestNumber"]);
        Assert.Equal("requestChanges", voted.Properties["Vote"]);
        Assert.Equal("2222222222222222222222222222222222222222", voted.Properties["HeadSha"]);
        Assert.Equal("voted", voted.Properties["Outcome"]);
        Assert.Equal(
            [
                "AuditEvent", "ClientId", "CredentialId", "HeadSha", "HostBaseUrl", "Outcome", "Provider", "PullRequestNumber", "RepositoryId", "TargetUserId",
                "Vote", "{OriginalFormat}"
            ],
            voted.Properties.Keys.Order(StringComparer.Ordinal));
        var refused = logger.Entries[1];
        Assert.Equal("vote", refused.Properties["Action"]);
        Assert.Equal("revision_changed", refused.Properties["Refusal"]);
    }

    [Fact]
    public void PullRequestVotedAndMerged_RemoveLineBreaksFromTheValuesOfTheRequest()
    {
        var audit = new PullRequestActionAudit(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Forgejo", "https://git.example.com", "acme/shop", 42);
        var logger = new CapturingLogger();
        var auditLog = new UserAccountAuditLog(logger);

        auditLog.PullRequestVoted(audit, "approve\r\nforged", "2222\nuser.disabled");
        auditLog.PullRequestMerged(audit, new PullRequestMergeAudit("3333\r\nuser.disabled", "squash\nforged", true, false, false, false), "merged");

        Assert.Equal("approveforged", logger.Entries[0].Properties["Vote"]);
        Assert.Equal("2222user.disabled", logger.Entries[0].Properties["HeadSha"]);
        Assert.Equal("3333user.disabled", logger.Entries[1].Properties["HeadSha"]);
        Assert.Equal("squashforged", logger.Entries[1].Properties["Strategy"]);
        Assert.DoesNotContain(
            logger.Entries, entry => entry.Message.Contains('\n', StringComparison.Ordinal) || entry.Message.Contains('\r', StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("close", "user.scm_pull_request_closed", "closed")]
    [InlineData("reopen", "user.scm_pull_request_reopened", "reopened")]
    [InlineData("ready", "user.scm_pull_request_ready", "ready")]
    [InlineData("draft", "user.scm_pull_request_drafted", "drafted")]
    public void PullRequestStateChanged_LogsTheEventAndTheOutcomeOfTheAction(string action, string auditEvent, string outcome)
    {
        var audit = new PullRequestActionAudit(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Forgejo", "https://git.example.com", "acme/shop", 42);
        var logger = new CapturingLogger();

        new UserAccountAuditLog(logger).PullRequestStateChanged(audit, action);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(auditEvent, entry.Properties["AuditEvent"]);
        Assert.Equal(outcome, entry.Properties["Outcome"]);
        Assert.Equal(audit.CredentialId, entry.Properties["CredentialId"]);
    }

    private static PullRequestCommentAudit CommentAudit() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Forgejo", "https://git.example.com", "acme/shop", 42, "file:src/cart.ts:5:77", "77");

    private sealed class CapturingLogger : ILogger<UserAccountAuditLog>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToDictionary();
            this.Entries.Add(new LogEntry(logLevel, properties, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(LogLevel Level, IReadOnlyDictionary<string, object?> Properties, string Message, Exception? Exception);
}
