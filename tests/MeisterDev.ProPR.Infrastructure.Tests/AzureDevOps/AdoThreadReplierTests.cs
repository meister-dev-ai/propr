// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Azure.Core;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public sealed class AdoThreadReplierTests
{
    [Fact]
    public async Task ReplyAsync_ReplyStoredWithoutAnAnswer_ReturnsItsIdAfterOneWrite()
    {
        const string organization = "https://dev.azure.com/testorg";
        var reviewer = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
        var client = Substitute.For<GitHttpClient>(new Uri(organization), new VssCredentials());
        var thread = new List<Comment> { new() { Id = 1, Content = "Why?", PublishedDate = DateTime.UtcNow } };
        client.CreateCommentAsync(Arg.Any<Comment>(), "repository", 7, 11, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task<Comment> (call) =>
            {
                var reply = call.Arg<Comment>();
                reply.Id = (short)(thread.Count + 1);
                reply.Author = new IdentityRef { Id = reviewer.ToString("D") };
                reply.PublishedDate = DateTime.UtcNow;
                thread.Add(reply);
                throw new VssServiceResponseException(HttpStatusCode.GatewayTimeout, "Gateway Timeout", null);
            });
        client.GetCommentsAsync("repository", 7, 11, Arg.Any<object>(), Arg.Any<CancellationToken>()).Returns(_ => [.. thread]);
        var replier = new AdoThreadReplier(
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            Substitute.For<IClientScmConnectionRepository>(),
            Substitute.For<IClientScmScopeRepository>(),
            TestPostedCommentComposer.Default,
            NullLogger<AdoThreadReplier>.Instance)
        {
            OpenSession = (_, _, _) => Task.FromResult(new AdoCommentSession(client, reviewer)),
            SettlingTime = TimeSpan.Zero,
        };

        var commentId = await replier.ReplyAsync(organization, "project", "repository", 7, 11, "The discount applies later.");

        Assert.Equal("2", commentId);
        Assert.Equal(2, thread.Count);
    }

    [Fact]
    public void FormatReplyText_PreservesReadableQuotesWhileNeutralizingUnsafeMarkup()
    {
        const string input = "Run dotnet \"$ProCursorDll\" after removing <script>alert('xss')</script>.";

        var reply = AdoThreadReplier.FormatReplyText(input, TestPostedCommentComposer.Default);

        Assert.Contains("\"$ProCursorDll\"", reply);
        Assert.DoesNotContain("&quot;", reply);
        Assert.Equal(-1, reply.IndexOf("<script>", StringComparison.Ordinal));
        Assert.Contains("<\u200Bscript>", reply);
    }

    [Fact]
    public void FormatReplyText_EndsWithTheMarker()
    {
        var reply = AdoThreadReplier.FormatReplyText(
            "Fixed in the latest push.",
            TestPostedCommentComposer.Default);

        Assert.StartsWith("Fixed in the latest push.", reply, StringComparison.Ordinal);
        Assert.EndsWith(TestPostedCommentComposer.Default.Text, reply, StringComparison.Ordinal);
    }
}
