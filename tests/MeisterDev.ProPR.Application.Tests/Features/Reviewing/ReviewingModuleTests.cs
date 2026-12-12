// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Queries.GetReviewJobProtocol;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing;

public sealed class ReviewingModuleTests
{
    [Fact]
    public async Task GetReviewJobProtocolHandler_WhenJobMissing_ReturnsNull()
    {
        var diagnosticsReader = Substitute.For<IReviewDiagnosticsReader>();
        diagnosticsReader.GetJobProtocolAsync(Arg.Any<Guid>(), ct: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<GetReviewJobProtocolResult?>(null));

        var handler = new GetReviewJobProtocolHandler(diagnosticsReader);

        var result = await handler.HandleAsync(new GetReviewJobProtocolQuery(Guid.NewGuid()), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetReviewJobProtocolHandler_WhenJobExists_ReturnsProtocols()
    {
        var jobId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var expected = new GetReviewJobProtocolResult(
            clientId,
            [
                new ReviewJobProtocolDto(
                    Guid.NewGuid(),
                    jobId,
                    1,
                    "posting",
                    null,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "Completed",
                    10,
                    5,
                    1,
                    0,
                    null,
                    null,
                    null,
                    null,
                    null,
                    []) { Provider = MeisterDev.ProPR.Domain.Enums.ScmProvider.AzureDevOps },
            ]);

        var diagnosticsReader = Substitute.For<IReviewDiagnosticsReader>();
        diagnosticsReader.GetJobProtocolAsync(jobId, ct: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<GetReviewJobProtocolResult?>(expected));

        var handler = new GetReviewJobProtocolHandler(diagnosticsReader);

        var result = await handler.HandleAsync(new GetReviewJobProtocolQuery(jobId), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(clientId, result!.ClientId);
        Assert.Single(result.Protocols);
        Assert.Equal("posting", result.Protocols[0].Label);
    }

    [Fact]
    public async Task GetReviewJobProtocolHandler_PreservesCommentRelevanceProtocolPayloads()
    {
        var jobId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var expected = new GetReviewJobProtocolResult(
            clientId,
            [
                new ReviewJobProtocolDto(
                    Guid.NewGuid(),
                    jobId,
                    1,
                    "src/Foo.cs",
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    "Completed",
                    10,
                    5,
                    1,
                    0,
                    null,
                    null,
                    null,
                    null,
                    null,
                    [
                        new ProtocolEventDto(
                            Guid.NewGuid(),
                            ProtocolEventKind.Operational,
                            "comment_relevance_filter_output",
                            DateTimeOffset.UtcNow,
                            null,
                            null,
                            "{\"filePath\":\"src/Foo.cs\"}",
                            null,
                            "{\"discarded\":[{\"reasonCodes\":[\"summary_level_only\"]}],\"degradedComponents\":[]}",
                            "comment-relevance",
                            null),
                    ]) { Provider = MeisterDev.ProPR.Domain.Enums.ScmProvider.AzureDevOps },
            ]);

        var diagnosticsReader = Substitute.For<IReviewDiagnosticsReader>();
        diagnosticsReader.GetJobProtocolAsync(jobId, ct: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<GetReviewJobProtocolResult?>(expected));

        var handler = new GetReviewJobProtocolHandler(diagnosticsReader);

        var result = await handler.HandleAsync(new GetReviewJobProtocolQuery(jobId), CancellationToken.None);

        Assert.NotNull(result);
        var protocol = Assert.Single(result!.Protocols);
        var evt = Assert.Single(protocol.Events);
        Assert.Equal("comment_relevance_filter_output", evt.Name);
        Assert.Contains("src/Foo.cs", evt.InputTextSample ?? string.Empty);
        Assert.Contains("summary_level_only", evt.OutputSummary ?? string.Empty);
    }
}
