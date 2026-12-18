// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

public sealed class AdoReviewContextToolsFactory(
    IProCursorGateway proCursorGateway,
    IOptions<AiReviewOptions> options,
    ILoggerFactory loggerFactory,
    IScmProviderRegistry providerRegistry,
    IStructuralCodeAnalyzer? structuralAnalyzer = null) : IReviewContextToolsFactory, IProviderReviewContextToolsFactory
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public IReviewContextTools Create(ReviewContextToolsRequest request)
    {
        if (request.Workspace is null)
        {
            throw new InvalidOperationException("A local review workspace is required but was not provided to the review context tools factory.");
        }

        var logger = loggerFactory.CreateLogger<LocalGitReviewContextTools>();
        return new LocalGitReviewContextTools(
            providerRegistry.GetSourceIdentityPolicy(request.CodeReview.Repository.Host.Provider)
                .PrepareProCursorSymbolContext(
                    request.CodeReview.Repository, request.SourceBranch,
                    request.CodeReview.Number, request.IterationId),
            request.Workspace,
            ProCursorReviewKnowledge.For(proCursorGateway),
            options,
            request,
            logger,
            structuralAnalyzer,
            ReviewHostServices.LinkedItems(providerRegistry, request.CodeReview.Repository.Host.Provider, logger));
    }
}
