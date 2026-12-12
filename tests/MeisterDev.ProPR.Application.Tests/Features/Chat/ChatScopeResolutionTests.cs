// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatScopeResolutionTests
{
    [Fact]
    public void TheDefaultScopeReachesEveryEnabledScopeWithItsRepositories()
    {
        var first = Scope("organization", Repository("acme/shop"), Repository("acme/billing"));
        var second = Scope("repository", Repository("acme/docs"));

        var scopes = ChatScopeResolution.ResolveScopes(ChatScopeSelection.Default, [first, second]);

        Assert.Equal(new[] { first.ScopeId, second.ScopeId }, scopes.Select(scope => scope.Scope.ScopeId));
        Assert.Equal(new[] { "acme/shop", "acme/billing" }, scopes[0].Repositories.Select(repository => repository.RepositoryId));
        Assert.Equal(new[] { "acme/docs" }, scopes[1].Repositories.Select(repository => repository.RepositoryId));
        Assert.Equal(new ChatScopeSummary(2, 3, 0), ChatScopeResolution.Summarize(scopes, []));
    }

    // A scope that an administrator disabled or deleted is no candidate any more, so it leaves the chat scope.
    [Fact]
    public void ASelectedScopeThatIsNoLongerEnabledLeavesTheScope()
    {
        var kept = Scope("organization", Repository("acme/shop"), Repository("acme/billing"));
        var selection = new ChatScopeSelection(
            ChatScmScopeMode.Selected,
            [new ChatScmScopeSelection(kept.ScopeId, [Repository("acme/shop")]), new ChatScmScopeSelection(Guid.NewGuid(), [])],
            ChatProCursorSourceMode.None,
            []);

        var scopes = ChatScopeResolution.ResolveScopes(selection, [kept]);

        var scope = Assert.Single(scopes);
        Assert.Equal("acme/shop", Assert.Single(scope.Repositories).RepositoryId);
    }

    [Fact]
    public void ARepositoryInTwoScopesOfOneConnectionCountsOnce()
    {
        var organization = Scope("organization", Repository("acme/shop"));
        var repository = organization with { ScopeId = Guid.NewGuid(), ScopeType = "repository" };

        var scopes = ChatScopeResolution.ResolveScopes(ChatScopeSelection.Default, [organization, repository]);

        Assert.Equal(new ChatScopeSummary(2, 1, 0), ChatScopeResolution.Summarize(scopes, []));
    }

    [Fact]
    public void TheSourceModeSelectsAllListedOrNoSources()
    {
        var docs = new ChatProCursorSourceCandidate(Guid.NewGuid(), "Docs", ProCursorSourceKind.AdoWiki);
        var code = new ChatProCursorSourceCandidate(Guid.NewGuid(), "Code", ProCursorSourceKind.Repository);
        IReadOnlyList<ChatProCursorSourceCandidate> sources = [docs, code];

        Assert.Equal(2, ChatScopeResolution.ResolveSources(ChatScopeSelection.Default, sources).Count);
        Assert.Equal(
            new[] { code },
            ChatScopeResolution.ResolveSources(
                ChatScopeSelection.Default with { ProCursorSourceMode = ChatProCursorSourceMode.Selected, ProCursorSourceIds = [code.SourceId] }, sources));
        Assert.Empty(ChatScopeResolution.ResolveSources(ChatScopeSelection.Default with { ProCursorSourceMode = ChatProCursorSourceMode.None }, sources));
    }
}
