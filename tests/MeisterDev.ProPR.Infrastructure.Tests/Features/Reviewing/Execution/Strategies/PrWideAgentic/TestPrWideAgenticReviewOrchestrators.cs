// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.PrWideAgentic;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.PrWideAgentic;

/// <summary>
///     Builds a <see cref="PrWideAgenticReviewOrchestrator" /> from the collaborators a test names. A collaborator the test
///     leaves out is the deterministic implementation the host also registers, or a substitute for the runtime resolver and
///     the store of model evidence.
/// </summary>
internal static class TestPrWideAgenticReviewOrchestrators
{
    public static PrWideAgenticReviewOrchestrator Create(
        AiReviewOptions? options = null,
        ILogger<PrWideAgenticReviewOrchestrator>? logger = null,
        IDeterministicReviewFindingGate? deterministicReviewFindingGate = null,
        IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders = null,
        IReviewClaimExtractor? reviewClaimExtractor = null,
        IReviewEvidenceCollector? reviewEvidenceCollector = null,
        ISummaryReconciliationService? summaryReconciliationService = null,
        IReviewFindingVerifier? reviewFindingVerifier = null,
        IAiRuntimeResolver? aiRuntimeResolver = null,
        IReviewFileResultStore? modelEvidenceStore = null)
    {
        return new PrWideAgenticReviewOrchestrator(
            Microsoft.Extensions.Options.Options.Create(options ?? new AiReviewOptions()),
            logger ?? NullLogger<PrWideAgenticReviewOrchestrator>.Instance,
            deterministicReviewFindingGate ?? new DeterministicReviewFindingGate(),
            reviewInvariantFactProviders ?? [],
            reviewClaimExtractor ?? new DeterministicReviewClaimExtractor(),
            reviewEvidenceCollector ?? new ReviewContextEvidenceCollector(),
            summaryReconciliationService ?? new SummaryReconciliationService(),
            reviewFindingVerifier ?? new DeterministicLocalReviewVerifier(),
            aiRuntimeResolver ?? Substitute.For<IAiRuntimeResolver>(),
            modelEvidenceStore ?? Substitute.For<IReviewFileResultStore>());
    }
}
