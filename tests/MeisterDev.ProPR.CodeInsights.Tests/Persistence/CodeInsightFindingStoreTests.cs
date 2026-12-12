// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.CodeInsights.Taxonomy;
using MeisterDev.ProPR.CodeInsights.Persistence;
using NSubstitute;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.CodeInsights.Classification;
using MeisterDev.ProPR.CodeInsights.Ports;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeisterDev.ProPR.CodeInsights.Tests.Persistence;

public sealed class CodeInsightFindingStoreTests : IDisposable
{
    private readonly MeisterProPRDbContext _dbContext;
    private readonly CodeInsightFindingStore _store;

    public CodeInsightFindingStoreTests()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"CodeInsightFindingStoreTests-{Guid.NewGuid():N}")
            .Options;
        this._dbContext = new MeisterProPRDbContext(options);
        this._store = new CodeInsightFindingStore(this._dbContext, CreateCodec());
    }

    public void Dispose()
    {
        this._dbContext.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupportedReviewTypesAreAuthoritativeWithUnknownAncillaryAxes(bool allAxesMissing)
    {
        var key = NewKey();
        var source = new FindingTypeClassification(
            ["logic-error"], [], CodeInsightFindingLevel.Member,
            CodeInsightFindingQualifier.Incorrect, 0.9, 1, FindingTypeClassification.ReviewSource);
        var classification =
            FindingTypeClassification.Merge([source, source with { CoreSlugs = ["concurrency"], Qualifier = CodeInsightFindingQualifier.Missing }])!;
        if (allAxesMissing)
        {
            using var document = JsonDocument.Parse(
                """
                {"finding_classification":{"types":["logic-error","concurrency"]}}
                """);
            classification = FindingTypeClassificationParser.ParseFinding(document.RootElement)!;
        }

        Assert.False(classification.IsComplete);
        await this._store.MaterialiseFindingsAsync(
            key, JobId, "partial", DateTimeOffset.UtcNow,
            [NewFindings()[0] with { FindingClassification = classification }]);
        var row = await this._dbContext.CodeInsightFindings.SingleAsync();
        Assert.Equal(
            ["concurrency", "logic-error"],
            await this._dbContext.CodeInsightFindingTags.OrderBy(tag => tag.CoreSlug).Select(tag => tag.CoreSlug).ToListAsync());
        Assert.NotNull(row.ClassifiedAt);
        Assert.Null(row.Qualifier);
        Assert.Equal(classification.Level, row.Level);
        Assert.Equal(classification.Confidence, row.ClassificationConfidence);
        Assert.Empty(await this._store.ListUnclassifiedAsync(10, 3));
        var classifier = Substitute.For<IFindingTypeClassifier>();
        var sweeper = new CodeInsightClassificationSweeper(
            this._store, classifier, Substitute.For<ICodeInsightTaxonomyService>(),
            Substitute.For<ICodeInsightsCollectionGate>(), NullLogger<CodeInsightClassificationSweeper>.Instance);
        Assert.Equal(0, (await sweeper.SweepOnceAsync()).Considered);
        await classifier.DidNotReceive().ClassifyAsync(Arg.Any<FindingClassificationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProducedClassificationSkipsBacklogAndRejectsStaleFallbackOrReplayWrites()
    {
        var key = NewKey();
        var classification = new FindingTypeClassification(
            ["logic-error", "concurrency"], [], CodeInsightFindingLevel.Member,
            CodeInsightFindingQualifier.Incorrect, 0.93, 1, FindingTypeClassification.ReviewSource);
        var snapshot = NewFindings()[0] with
        {
            FindingClassification = classification,
            RiskAssessment = new FindingRiskAssessment(
                FindingImpact.Low, FindingLikelihood.Unlikely, "Bounded.", "Rare input.",
                "review_model", FindingRiskAssessment.CurrentRubricVersion, FindingConfidence.Certain, "The path is deterministic."),
        };
        await this._store.MaterialiseFindingsAsync(key, JobId, "typed", DateTimeOffset.UtcNow, [snapshot]);
        var row = await this._dbContext.CodeInsightFindings.SingleAsync();
        Assert.NotNull(row.ClassifiedAt);
        Assert.Equal(0.93, row.ClassificationConfidence);
        Assert.Equal(FindingConfidence.Certain, row.Confidence);
        Assert.Equal(0, row.ClassificationAttempts);
        Assert.Empty(await this._store.ListUnclassifiedAsync(10, 3));
        await this._store.ApplyClassificationAsync(
            row.Id,
            new(["naming-clarity"], [], CodeInsightFindingLevel.File, CodeInsightFindingQualifier.Missing, 0.1, "finding-type-v1"));
        await this._store.MaterialiseFindingsAsync(
            key, Guid.NewGuid(), "typed", DateTimeOffset.UtcNow,
            [snapshot with { FindingClassification = classification with { CoreSlugs = ["security"] } }]);
        await this._store.MaterialiseFindingsAsync(
            key, Guid.NewGuid(), "typed", DateTimeOffset.UtcNow,
            [snapshot with { FindingClassification = null }]);
        Assert.Equal(row.Id, (await this._dbContext.CodeInsightFindings.SingleAsync()).Id);
        Assert.Equal(JobId, row.JobId);
        Assert.Equal(0.93, row.ClassificationConfidence);
        Assert.Equal(
            ["concurrency", "logic-error"],
            await this._dbContext.CodeInsightFindingTags.OrderBy(tag => tag.CoreSlug).Select(tag => tag.CoreSlug).ToListAsync());
    }

    [Fact]
    public async Task ProducedClassificationEnrichesLegacyRowsAndFiltersForeignCustomIdsButRetainsRetiredCapturedTags()
    {
        var key = NewKey();
        var ownId = Guid.NewGuid();
        var foreignId = Guid.NewGuid();
        this._dbContext.CodeInsightCustomTags.AddRange(
            new CodeInsightCustomTag
            {
                Id = ownId, ClientId = key.ClientId, Slug = "tenant-boundary", DisplayName = "Tenant boundary", Definition = "Definition",
                RetiredAt = DateTimeOffset.UtcNow
            },
            new CodeInsightCustomTag
                { Id = foreignId, ClientId = Guid.NewGuid(), Slug = "secret-client-tag", DisplayName = "Other client", Definition = "Definition" });
        await this._dbContext.SaveChangesAsync();
        var snapshot = NewFindings()[0];
        await this._store.MaterialiseFindingsAsync(key, JobId, "legacy", DateTimeOffset.UtcNow, [snapshot]);
        var row = await this._dbContext.CodeInsightFindings.SingleAsync();
        Assert.Single(await this._store.ListUnclassifiedAsync(10, 3));
        await this._store.ApplyClassificationAsync(
            row.Id,
            new(["naming-clarity"], [], CodeInsightFindingLevel.File, CodeInsightFindingQualifier.Missing, 0.1, "finding-type-v1"));
        var classification = new FindingTypeClassification(
            ["logic-error"],
            [new(ownId, "tenant-boundary", "Captured label"), new(foreignId, "secret-client-tag", "Forged"), new(Guid.NewGuid(), "unknown", "Unknown")],
            CodeInsightFindingLevel.Member, CodeInsightFindingQualifier.Incorrect, 0.93, 1, FindingTypeClassification.ReviewSource);
        await this._store.MaterialiseFindingsAsync(
            key, JobId, "legacy", DateTimeOffset.UtcNow,
            [snapshot with { FindingClassification = classification }]);
        Assert.Equal(["logic-error"], await this._dbContext.CodeInsightFindingTags.Where(tag => tag.IsCore).Select(tag => tag.CoreSlug).ToListAsync());
        Assert.Equal([ownId], await this._dbContext.CodeInsightFindingTags.Where(tag => !tag.IsCore).Select(tag => tag.CustomTagId!.Value).ToListAsync());
        Assert.Empty(await this._store.ListUnclassifiedAsync(10, 3));
    }

    [Theory]
    [InlineData(FindingConfidence.Low)]
    [InlineData(FindingConfidence.Medium)]
    [InlineData(FindingConfidence.High)]
    [InlineData(FindingConfidence.Certain)]
    public async Task RiskAssessmentRoundTripsWithProtectedReasonsAndQueryableDimensions(FindingConfidence confidence)
    {
        var key = NewKey();
        var risk = new FindingRiskAssessment(
            FindingImpact.Critical, FindingLikelihood.Likely,
            "Stored credentials become public", "Every request exposes the value", "review-generation", FindingRiskAssessment.CurrentRubricVersion,
            confidence, "The response serializes the stored secret.");
        var snapshot = NewFindings()[0] with { RiskAssessment = risk };
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-risk", DateTimeOffset.UtcNow, [snapshot]);
        this._dbContext.ChangeTracker.Clear();
        var entity = Assert.Single(await this._dbContext.CodeInsightFindings.ToListAsync());
        Assert.Equal(FindingImpact.Critical, entity.Impact);
        Assert.Equal(FindingRiskSeverity.Critical, entity.RiskSeverity);
        Assert.Equal(confidence, entity.Confidence);
        await this._store.ApplyClassificationAsync(
            entity.Id,
            new CodeInsightClassification(["logic-error"], [], CodeInsightFindingLevel.Member, CodeInsightFindingQualifier.Incorrect, 0.91, "test-classifier"));
        Assert.Equal(0.91, entity.ClassificationConfidence);
        Assert.Equal(confidence, entity.Confidence);
        Assert.DoesNotContain(risk.ImpactReason!, entity.EncryptedRiskAssessment!);
        Assert.DoesNotContain(risk.ConfidenceReason!, entity.EncryptedRiskAssessment!);
        var view = Assert.Single(await this._store.GetFindingsForPullRequestAsync(key));
        Assert.Equal(risk, view.RiskAssessment);
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-risk", DateTimeOffset.UtcNow, [snapshot with { RiskAssessment = null }]);
        Assert.Equal(risk, Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayEnrichesOnlyMissingCompatibleConfidenceAndRetainsKnownEvidence(bool conflict)
    {
        var key = NewKey();
        var original = new FindingRiskAssessment(
            FindingImpact.High, FindingLikelihood.Unlikely, "A record is lost.", "Rare input.",
            "review-generation", FindingRiskAssessment.CurrentRubricVersion);
        var snapshot = NewFindings()[0] with { RiskAssessment = original };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        var entity = await this._dbContext.CodeInsightFindings.SingleAsync();
        var initialTime = DateTimeOffset.UnixEpoch;
        entity.PerformanceEvidenceUpdatedAt = initialTime;
        await this._dbContext.SaveChangesAsync();
        var supplied = new FindingRiskAssessment(
            conflict ? FindingImpact.Low : original.Impact, original.Likelihood, original.ImpactReason, original.LikelihoodReason,
            "review_model", FindingRiskAssessment.CurrentRubricVersion, FindingConfidence.Certain, "A deterministic reproduction confirms the loss.",
            "evidence_verification");
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot with { RiskAssessment = supplied }]);
        var enriched = Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment!;
        Assert.Equal(original.Impact, enriched.Impact);
        Assert.Equal(original.ImpactReason, enriched.ImpactReason);
        Assert.Equal(original.Source, enriched.Source);
        Assert.Equal(conflict ? FindingConfidence.Unknown : FindingConfidence.Certain, enriched.Confidence);
        Assert.Equal(conflict ? original.ConfidenceSource : "evidence_verification", enriched.ConfidenceSource);
        var replayTime = (await this._dbContext.CodeInsightFindings.SingleAsync()).PerformanceEvidenceUpdatedAt;
        if (conflict)
        {
            Assert.Equal(initialTime, replayTime);
        }
        else
        {
            Assert.True(replayTime > initialTime);
        }

        var retainedTime = DateTimeOffset.UnixEpoch.AddDays(1);
        entity.PerformanceEvidenceUpdatedAt = retainedTime;
        await this._dbContext.SaveChangesAsync();
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        Assert.Equal(enriched, Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment);
        Assert.Equal(retainedTime, (await this._dbContext.CodeInsightFindings.SingleAsync()).PerformanceEvidenceUpdatedAt);
    }

    [Theory]
    [InlineData(false, "message")]
    [InlineData(false, "path")]
    [InlineData(false, "line")]
    [InlineData(true, "message")]
    [InlineData(true, "path")]
    [InlineData(true, "line")]
    public async Task ReplayedDifferentClaimCannotSupplyConfidenceForTheRetainedFinding(bool assessed, string changedField)
    {
        var key = NewKey();
        var risk = new FindingRiskAssessment(
            FindingImpact.High, FindingLikelihood.Unlikely, "A record is lost.", "Rare input.",
            "review_model", FindingRiskAssessment.CurrentRubricVersion);
        var recorded = assessed ? risk : null;
        var snapshot = NewFindings()[0] with { RiskAssessment = recorded };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        var supplied = new FindingRiskAssessment(
            risk.Impact, risk.Likelihood, risk.ImpactReason, risk.LikelihoodReason, risk.Source, risk.RubricVersion,
            FindingConfidence.Certain, "A reproduction confirms another claim.");
        var replay = snapshot with { RiskAssessment = supplied };
        replay = changedField switch
        {
            "message" => replay with { Message = "A different claim." },
            "path" => replay with { FilePath = "src/Other.cs" },
            _ => replay with { LineNumber = 99 },
        };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [replay]);
        Assert.Equal(recorded, Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment);
        Assert.Equal(FindingConfidence.Unknown, (await this._dbContext.CodeInsightFindings.SingleAsync()).Confidence);
    }

    [Theory]
    [InlineData(null, "finding-risk-v1")]
    [InlineData("review_model", "future")]
    public async Task UnusableRecordedProvenanceDoesNotRefreshConfidenceEvidence(string? source, string version)
    {
        var key = NewKey();
        var risk = new FindingRiskAssessment(FindingImpact.High, FindingLikelihood.Unlikely, "A record is lost.", "Rare input.", source, version);
        var snapshot = NewFindings()[0] with { RiskAssessment = risk };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        var stored = await this._dbContext.CodeInsightFindings.SingleAsync();
        stored.PerformanceEvidenceUpdatedAt = DateTimeOffset.UnixEpoch;
        await this._dbContext.SaveChangesAsync();
        var encrypted = stored.EncryptedRiskAssessment;
        var supplied = new FindingRiskAssessment(
            risk.Impact, risk.Likelihood, risk.ImpactReason, risk.LikelihoodReason,
            "review_model", FindingRiskAssessment.CurrentRubricVersion, FindingConfidence.Certain, "The complete path proves the claim.");
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot with { RiskAssessment = supplied }]);
        Assert.Equal(FindingConfidence.Unknown, stored.Confidence);
        Assert.Equal(encrypted, stored.EncryptedRiskAssessment);
        Assert.Equal(DateTimeOffset.UnixEpoch, stored.PerformanceEvidenceUpdatedAt);
    }

    [Theory]
    [InlineData("finding-risk-v1", "finding-risk-v2")]
    [InlineData("finding-risk-v2", "finding-risk-v1")]
    public async Task ReplayDoesNotAddConfidenceAcrossRubricVersions(string recordedVersion, string suppliedVersion)
    {
        var key = NewKey();
        var risk = new FindingRiskAssessment(
            FindingImpact.High, FindingLikelihood.Unlikely, "A record is lost.", "Rare input.", "review_model", recordedVersion);
        var snapshot = NewFindings()[0] with { RiskAssessment = risk };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        var stored = await this._dbContext.CodeInsightFindings.SingleAsync();
        var supplied = new FindingRiskAssessment(
            risk.Impact, risk.Likelihood, risk.ImpactReason, risk.LikelihoodReason, "review_model", suppliedVersion,
            FindingConfidence.Certain, "The complete path proves the claim.", "evidence_verification");
        Assert.Equal(FindingConfidence.Certain, supplied.Confidence);

        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot with { RiskAssessment = supplied }]);

        Assert.Equal(FindingConfidence.Unknown, stored.Confidence);
        var retained = Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment!;
        Assert.Equal(risk, retained);
        Assert.Equal(FindingRiskSeverity.Medium, retained.Severity);
        Assert.Equal(FindingRiskSeverity.Medium, stored.RiskSeverity);
    }

    [Theory]
    [InlineData("finding-risk-v1")]
    [InlineData("finding-risk-v2")]
    public async Task ReplayAddsConfidenceWhenBothAssessmentsUseTheSameSupportedRubric(string version)
    {
        var key = NewKey();
        var risk = new FindingRiskAssessment(FindingImpact.High, FindingLikelihood.Unlikely, "A record is lost.", "Rare input.", "review_model", version);
        var snapshot = NewFindings()[0] with { RiskAssessment = risk };
        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot]);
        var supplied = new FindingRiskAssessment(
            risk.Impact, risk.Likelihood, risk.ImpactReason, risk.LikelihoodReason, "review_model", version,
            FindingConfidence.Certain, "The complete path proves the claim.", "evidence_verification");

        await this._store.MaterialiseFindingsAsync(key, JobId, "revision", DateTimeOffset.UtcNow, [snapshot with { RiskAssessment = supplied }]);

        var retained = Assert.Single(await this._store.GetFindingsForPullRequestAsync(key)).RiskAssessment!;
        Assert.Equal(FindingConfidence.Certain, retained.Confidence);
        Assert.Equal(version, retained.RubricVersion);
        Assert.Equal(FindingRiskSeverity.Medium, retained.Severity);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task HistoricalReadersRejectNullArgumentsBeforeCreatingAContext(bool nativeFindings, bool nullKey)
    {
        var factory = Substitute.For<IDbContextFactory<MeisterProPRDbContext>>();
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromException<MeisterProPRDbContext>(new InvalidOperationException("The invalid read created a context.")));
        var store = new CodeInsightFindingStore(this._dbContext, CreateCodec(), factory);
        var key = nullKey ? null! : NewKey();
        var scope = nullKey ? string.Empty : null!;

        var exception = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            if (nativeFindings)
            {
                await store.GetNativeFeedbackFindingsAsync(key, scope);
            }
            else
            {
                await store.GetHistoricalMissThreadIdsAsync(key, scope);
            }
        });

        Assert.Equal(nullKey ? "key" : "providerScope", exception.ParamName);
        await factory.DidNotReceive().CreateDbContextAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("AzureDevOps:https://ado.example.test/collection")]
    [InlineData(" AzureDevOps:https://ado.example.test/collection ")]
    public async Task HistoricalReadersKeepExactLegacyAndNonblankNamespaces(string scope)
    {
        var key = NewKey();
        string[] scopes = ["", " \t", "AzureDevOps:https://ado.example.test/collection", " AzureDevOps:https://ado.example.test/collection "];
        var source = NewFindings()[0];
        await this._store.MaterialiseFindingsAsync(
            key, JobId, "rev", DateTimeOffset.UtcNow,
            scopes.Select((value, ordinal) => source with { Ordinal = ordinal, ProviderScope = value, ProviderThreadId = $"own-{ordinal}" }).ToList());
        for (var index = 0; index < scopes.Length; index++)
        {
            await this._store.RecordMissAsync(key, Miss($"human-{index}") with { ProviderScope = scopes[index] });
        }

        var finding = Assert.Single(await this._store.GetNativeFeedbackFindingsAsync(key, scope));
        var miss = Assert.Single(await this._store.GetHistoricalMissThreadIdsAsync(key, scope));

        var expectedOrdinal = Array.IndexOf(scopes, scope);
        Assert.Equal(scope, finding.Finding.ProviderScope);
        Assert.Equal(expectedOrdinal, finding.Finding.Ordinal);
        Assert.Equal($"human-{expectedOrdinal}", miss);
    }

    [Fact]
    public async Task HistoricalReadersReturnEmptyForAnAbsentAggregateWithoutReadingAnotherPullRequest()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev", DateTimeOffset.UtcNow, NewFindings());
        await this._store.RecordMissAsync(key, Miss());
        var absent = key with { PullRequestId = key.PullRequestId + 1 };

        Assert.Empty(await this._store.GetNativeFeedbackFindingsAsync(absent, string.Empty));
        Assert.Empty(await this._store.GetHistoricalMissThreadIdsAsync(absent, string.Empty));
        Assert.NotEmpty(await this._store.GetNativeFeedbackFindingsAsync(key, string.Empty));
        Assert.Single(await this._store.GetHistoricalMissThreadIdsAsync(key, string.Empty));
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_AssignsSurrogateIdsAndRoundTripsEveryField()
    {
        var key = NewKey();
        var observedAt = DateTimeOffset.UtcNow;

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, NewFindings());

        var stored = await this._store.GetFindingsForPullRequestAsync(key);
        Assert.Equal(2, stored.Count);

        Assert.All(stored, finding => Assert.NotEqual(Guid.Empty, finding.Id));
        Assert.Equal(stored.Count, stored.Select(finding => finding.Id).Distinct().Count());

        Assert.Equal("src/Service.cs", stored[0].FilePath);
        Assert.Equal(42, stored[0].LineNumber);
        Assert.Equal(CommentSeverity.Error, stored[0].Severity);
        Assert.Equal("Null dereference", stored[0].Message);
        Assert.Equal("thread-1", stored[0].ProviderThreadId);
        Assert.Equal(JobId, stored[0].JobId);
        Assert.Equal("rev-1", stored[0].RevisionKey);

        // A pull-request-level finding has no anchor and no provider thread of its own.
        Assert.Null(stored[1].FilePath);
        Assert.Null(stored[1].LineNumber);
        Assert.Null(stored[1].ProviderThreadId);
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_RecordsWhichModelProducedTheFindingAndLeavesItNullWhenUnknown()
    {
        // Both identities, because the configured name can be repointed at a different remote model, and a pass
        // that reported no model stays unattributed rather than inheriting another pass's label.
        var key = NewKey();

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var stored = await this._dbContext.CodeInsightFindings
            .OrderBy(finding => finding.Ordinal)
            .ToListAsync();

        Assert.Equal("gpt-5.4-mini", stored[0].OriginModelId);
        Assert.Equal("thrifty-reviewer", stored[0].OriginLogicalModelName);
        Assert.Null(stored[1].OriginModelId);
        Assert.Null(stored[1].OriginLogicalModelName);
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_RecordsTheDefinitionTheFindingSitsInAndLeavesItNullWhenUnplaced()
    {
        // What makes findings countable per part of a codebase rather than only per file. A pull-request-level
        // finding sits in no definition, and must not borrow one.
        var key = NewKey();

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var stored = await this._dbContext.CodeInsightFindings
            .OrderBy(finding => finding.Ordinal)
            .ToListAsync();

        Assert.Equal("Process", stored[0].OriginSymbolName);
        Assert.Equal("Method", stored[0].OriginSymbolKind);
        Assert.Null(stored[1].OriginSymbolName);
        Assert.Null(stored[1].OriginSymbolKind);
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_StoresTheMessageEncryptedAtRest()
    {
        var key = NewKey();

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var raw = await this._dbContext.CodeInsightFindings
            .Select(finding => finding.EncryptedMessage)
            .ToListAsync();

        Assert.All(raw, message => Assert.DoesNotContain("Null dereference", message, StringComparison.Ordinal));
        Assert.All(raw, message => Assert.NotEqual("Null dereference", message));
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_ReprocessingTheSameIncrementIsIdempotentAndKeepsIds()
    {
        var key = NewKey();
        var observedAt = DateTimeOffset.UtcNow;

        var firstCreated = await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, NewFindings());
        var firstIds = (await this._store.GetFindingsForPullRequestAsync(key))
            .Select(finding => finding.Id)
            .ToList();

        var secondCreated = await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, NewFindings());
        var secondIds = (await this._store.GetFindingsForPullRequestAsync(key))
            .Select(finding => finding.Id)
            .ToList();

        Assert.Equal(2, firstCreated);
        Assert.Equal(0, secondCreated);
        // Re-materialising must not hand out new surrogates: every tag, disposition, and memory link already
        // pointing at the old ids would otherwise be orphaned.
        Assert.Equal(firstIds, secondIds);
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_ASecondIncrementAddsItsOwnFindings()
    {
        var key = NewKey();
        var observedAt = DateTimeOffset.UtcNow;

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, NewFindings());
        await this._store.MaterialiseFindingsAsync(key, Guid.NewGuid(), "rev-2", observedAt, NewFindings());

        var stored = await this._store.GetFindingsForPullRequestAsync(key);
        Assert.Equal(4, stored.Count);
        Assert.Equal(2, stored.Count(finding => finding.RevisionKey == "rev-1"));
        Assert.Equal(2, stored.Count(finding => finding.RevisionKey == "rev-2"));
    }

    [Fact]
    public async Task MaterialiseFindingsAsync_ARepostFillsInAProviderThreadWithoutErasingAKnownOne()
    {
        var key = NewKey();
        var observedAt = DateTimeOffset.UtcNow;

        // First pass: the anchored finding was posted, the pull-request-level one was not.
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, NewFindings());

        // Second pass posts nothing at all; a known join key must survive it.
        var unposted = NewFindings()
            .Select(finding => finding with { ProviderThreadId = null, ProviderCommentId = null })
            .ToList();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", observedAt, unposted);

        var stored = await this._store.GetFindingsForPullRequestAsync(key);
        Assert.Equal("thread-1", stored[0].ProviderThreadId);
    }

    [Fact]
    public async Task FindByProviderThreadAsync_ReturnsTheFindingAndNullForAnUnknownThread()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var match = await this._store.FindByProviderThreadAsync(key.ClientId, key.RepositoryId, key.PullRequestId, "thread-1");
        var miss = await this._store.FindByProviderThreadAsync(key.ClientId, key.RepositoryId, key.PullRequestId, "thread-unknown");

        Assert.NotNull(match);
        Assert.Equal("Null dereference", match.Message);
        // A thread raised before collection was enabled has no record; the caller must skip, not invent one.
        Assert.Null(miss);
    }

    [Fact]
    public async Task FindByProviderThreadAsync_DoesNotLeakAcrossClients()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var otherClient = await this._store.FindByProviderThreadAsync(Guid.NewGuid(), key.RepositoryId, key.PullRequestId, "thread-1");

        Assert.Null(otherClient);
    }

    [Fact]
    public async Task TouchPullRequestAsync_MovesTheRetentionAnchorForwardOnly()
    {
        var key = NewKey();
        var later = DateTimeOffset.UtcNow;
        var earlier = later.AddDays(-5);

        await this._store.TouchPullRequestAsync(key, "Active", later);
        await this._store.TouchPullRequestAsync(key, "Completed", earlier);

        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync();
        // A late-arriving older observation must not shorten the window the aggregate has left.
        Assert.Equal(later, aggregate.LastActivityAt);
        Assert.Equal("Completed", aggregate.PullRequestState);
    }

    [Fact]
    public async Task TouchPullRequestAsync_RecordsTheRepositoryDisplayNameAndKeepsItWhenALaterTouchHasNone()
    {
        // The provider's identifier is what everything keys on, but for several providers it is a bare number, so
        // the display name is recorded alongside it. A caller that does not know a name (the human-thread harvest)
        // must not erase the one a review reported.
        var key = NewKey();

        await this._store.TouchPullRequestAsync(key, "Active", DateTimeOffset.UtcNow, "Payments API");
        await this._store.TouchPullRequestAsync(key, "Completed", DateTimeOffset.UtcNow);

        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync();
        Assert.Equal("Payments API", aggregate.RepositoryName);
    }

    [Fact]
    public async Task TouchPullRequestAsync_ARenamedRepositoryCatchesUpOnItsNextReview()
    {
        var key = NewKey();

        await this._store.TouchPullRequestAsync(key, "Active", DateTimeOffset.UtcNow, "old-name");
        await this._store.TouchPullRequestAsync(key, "Active", DateTimeOffset.UtcNow, "new-name");

        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync();
        Assert.Equal("new-name", aggregate.RepositoryName);
    }

    [Fact]
    public async Task PurgeExpiredAsync_RemovesExpiredAggregatesWithTheirFindingsAndKeepsFreshOnes()
    {
        var expiredKey = NewKey();
        var freshKey = new CodeInsightPullRequestKey(expiredKey.ClientId, "repo-2", 200);
        var now = DateTimeOffset.UtcNow;

        await this._store.MaterialiseFindingsAsync(expiredKey, JobId, "rev-1", now.AddDays(-40), NewFindings());
        await this._store.MaterialiseFindingsAsync(freshKey, JobId, "rev-1", now, NewFindings());

        var removed = await this._store.PurgeExpiredAsync(now.AddDays(-30));

        Assert.Equal(1, removed);
        Assert.Empty(await this._store.GetFindingsForPullRequestAsync(expiredKey));
        Assert.Equal(2, (await this._store.GetFindingsForPullRequestAsync(freshKey)).Count);
        Assert.Single(await this._dbContext.CodeInsightPullRequests.ToListAsync());
        Assert.Equal(2, await this._dbContext.CodeInsightFindings.CountAsync());
    }

    [Fact]
    public async Task PurgeForClientAsync_RemovesEverythingForThatClientOnly()
    {
        var key = NewKey();
        var otherClientKey = new CodeInsightPullRequestKey(Guid.NewGuid(), "repo-1", 100);
        var now = DateTimeOffset.UtcNow;

        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", now, NewFindings());
        await this._store.MaterialiseFindingsAsync(otherClientKey, JobId, "rev-1", now, NewFindings());

        var removed = await this._store.PurgeForClientAsync(key.ClientId);

        Assert.Equal(1, removed);
        Assert.Empty(await this._store.GetFindingsForPullRequestAsync(key));
        Assert.Equal(2, (await this._store.GetFindingsForPullRequestAsync(otherClientKey)).Count);
    }

    [Fact]
    public async Task GetFindingsForPullRequestAsync_ReturnsEmptyForAnUncollectedPullRequest()
    {
        Assert.Empty(await this._store.GetFindingsForPullRequestAsync(NewKey()));
    }

    [Fact]
    public async Task ListUnclassifiedAsync_ReturnsCollectedFindingsWithTheirClientAndDecryptedText()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var pending = await this._store.ListUnclassifiedAsync(limit: 10, maxAttempts: 3);

        Assert.Equal(2, pending.Count);
        // The classifier needs the client (for its model, vocabulary, and gate) and the plain text.
        Assert.All(pending, finding => Assert.Equal(key.ClientId, finding.ClientId));
        Assert.Contains(pending, finding => finding.Message == "Null dereference");
        Assert.All(pending, finding => Assert.Equal(0, finding.Attempts));
    }

    [Fact]
    public async Task ListUnclassifiedAsync_HonoursTheBatchLimit()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());

        var pending = await this._store.ListUnclassifiedAsync(limit: 1, maxAttempts: 3);

        Assert.Single(pending);
    }

    [Fact]
    public async Task ListUnclassifiedAsync_SkipsFindingsThatHaveExhaustedTheirAttempts()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var first = (await this._store.ListUnclassifiedAsync(10, 3)).First();

        await this._store.RecordClassificationAttemptAsync(first.Id);
        await this._store.RecordClassificationAttemptAsync(first.Id);
        await this._store.RecordClassificationAttemptAsync(first.Id);

        var pending = await this._store.ListUnclassifiedAsync(limit: 10, maxAttempts: 3);

        // A finding the model simply cannot place must stop costing a call on every sweep.
        Assert.DoesNotContain(pending, finding => finding.Id == first.Id);
        Assert.Equal(1, await this._store.CountUnclassifiedAsync(maxAttempts: 3));
    }

    [Fact]
    public async Task ApplyClassificationAsync_StoresTagsLevelQualifierAndConfidenceAndClearsTheBacklogEntry()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var pending = (await this._store.ListUnclassifiedAsync(10, 3)).First();

        await this._store.ApplyClassificationAsync(pending.Id, Classification("logic-error", "security"));

        var stored = await this._dbContext.CodeInsightFindings.SingleAsync(finding => finding.Id == pending.Id);
        Assert.Equal(CodeInsightFindingLevel.Member, stored.Level);
        Assert.Equal(CodeInsightFindingQualifier.Missing, stored.Qualifier);
        Assert.Equal(0.8, stored.ClassificationConfidence);
        Assert.NotNull(stored.ClassifiedAt);
        Assert.Equal(1, stored.ClassificationAttempts);

        var tags = await this._dbContext.CodeInsightFindingTags
            .Where(tag => tag.CodeInsightFindingId == pending.Id)
            .ToListAsync();
        Assert.Equal(2, tags.Count);
        Assert.All(tags, tag => Assert.True(tag.IsCore));
        Assert.All(tags, tag => Assert.Equal("test-classifier", tag.ClassifierVersion));
        Assert.All(tags, tag => Assert.Equal(CodeInsightCoreTaxonomy.Version, tag.TaxonomyVersion));

        Assert.DoesNotContain(
            await this._store.ListUnclassifiedAsync(10, 3),
            finding => finding.Id == pending.Id);
    }

    [Fact]
    public async Task ApplyClassificationAsync_ReplacesRatherThanAddsSoNoTypeIsCountedTwice()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var pending = (await this._store.ListUnclassifiedAsync(10, 3)).First();

        await this._store.ApplyClassificationAsync(pending.Id, Classification("logic-error", "security"));
        await this._store.ApplyClassificationAsync(pending.Id, Classification("logic-error"));

        var tags = await this._dbContext.CodeInsightFindingTags
            .Where(tag => tag.CodeInsightFindingId == pending.Id)
            .ToListAsync();

        // A re-classification leaves one set of tags, not two overlapping ones, every count it feeds would
        // otherwise be inflated with nothing to catch it.
        Assert.Single(tags);
        Assert.Equal("logic-error", tags[0].CoreSlug);
    }

    [Fact]
    public async Task ApplyClassificationAsync_DeduplicatesARepeatedTypeWithinOneVerdict()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var pending = (await this._store.ListUnclassifiedAsync(10, 3)).First();

        await this._store.ApplyClassificationAsync(
            pending.Id,
            Classification("logic-error", "logic-error", "LOGIC-ERROR"));

        Assert.Single(
            await this._dbContext.CodeInsightFindingTags
                .Where(tag => tag.CodeInsightFindingId == pending.Id)
                .ToListAsync());
    }

    [Fact]
    public async Task ApplyClassificationAsync_ForAnUnknownFinding_IsANoOp()
    {
        await this._store.ApplyClassificationAsync(Guid.CreateVersion7(), Classification("logic-error"));

        Assert.Empty(await this._dbContext.CodeInsightFindingTags.ToListAsync());
    }

    [Fact]
    public async Task RecordClassificationAttemptAsync_CountsUpWithoutMarkingTheFindingClassified()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var pending = (await this._store.ListUnclassifiedAsync(10, 3)).First();

        await this._store.RecordClassificationAttemptAsync(pending.Id);

        var stored = await this._dbContext.CodeInsightFindings.SingleAsync(finding => finding.Id == pending.Id);
        Assert.Equal(1, stored.ClassificationAttempts);
        Assert.Null(stored.ClassifiedAt);
        Assert.Contains(await this._store.ListUnclassifiedAsync(10, 3), finding => finding.Id == pending.Id);
    }

    [Fact]
    public async Task RecordDispositionAsync_StoresTheOutcomeWithItsSourceSignals()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();

        var decided = await this._store.RecordDispositionAsync(finding.Id, Disposition());

        Assert.True(decided);
        var stored = await this._store.GetDispositionAsync(finding.Id);
        Assert.NotNull(stored);
        Assert.Equal(CodeInsightDisposition.Addressed, stored.Disposition);
        // The signals travel with the verdict, so a disagreement can be settled from what it was derived
        // from rather than by re-judging a thread that has since moved on.
        Assert.Equal(ThreadResolutionIntent.ClaimsFix, stored.SourceIntent);
        Assert.Equal(ThreadAnchorCodeChange.Changed, stored.SourceCodeChange);
    }

    [Fact]
    public async Task RecordDispositionAsync_StoresARejectionReasonAndReadsItBack()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();

        await this._store.RecordDispositionAsync(
            finding.Id,
            Disposition(CodeInsightDisposition.Dismissed, CodeInsightRejectionReason.OutOfScope));

        var stored = await this._store.GetDispositionAsync(finding.Id);
        Assert.Equal(CodeInsightRejectionReason.OutOfScope, stored!.RejectionReason);
    }

    [Fact]
    public async Task RecordDispositionAsync_WithNoReason_StoresNoneRatherThanADefault()
    {
        // A finding that was fixed was never rejected, so there is no reason to record. Storing the first enum
        // value instead would put "the reviewer was wrong" on an outcome that says the opposite.
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();

        await this._store.RecordDispositionAsync(finding.Id, Disposition());

        var stored = await this._store.GetDispositionAsync(finding.Id);
        Assert.Null(stored!.RejectionReason);
    }

    [Fact]
    public async Task RecordDispositionAsync_LeavesAnAlreadyDecidedOutcomeUntouched()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();
        await this._store.RecordDispositionAsync(finding.Id, Disposition());

        var second = await this._store.RecordDispositionAsync(
            finding.Id,
            Disposition(CodeInsightDisposition.FalsePositive));

        Assert.False(second);
        // Exactly one outcome per finding, and it is the first one: a metric already computed from it must
        // not change underneath a report.
        Assert.Single(await this._dbContext.CodeInsightFindingDispositions.ToListAsync());
        Assert.Equal(
            CodeInsightDisposition.Addressed,
            (await this._store.GetDispositionAsync(finding.Id))!.Disposition);
    }

    [Fact]
    public async Task RecordDispositionAsync_ForAnUnknownFinding_RecordsNothing()
    {
        var decided = await this._store.RecordDispositionAsync(Guid.CreateVersion7(), Disposition());

        Assert.False(decided);
        Assert.Empty(await this._dbContext.CodeInsightFindingDispositions.ToListAsync());
    }

    [Fact]
    public async Task GetDispositionAsync_ReturnsNullWhileTheThreadIsStillOpen()
    {
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();

        Assert.Null(await this._store.GetDispositionAsync(finding.Id));
    }

    [Fact]
    public async Task RecordMissAsync_HarvestsAHumanThreadWithItsThreeJudgementsAndEncryptsTheDiscussion()
    {
        var key = NewKey();

        var recorded = await this._store.RecordMissAsync(key, Miss());

        Assert.True(recorded);
        var misses = await this._store.GetMissesForPullRequestAsync(key);
        var stored = Assert.Single(misses);
        Assert.Equal("thread-9", stored.ProviderThreadId);
        Assert.True(stored.CountsAsMiss);
        Assert.True(stored.IsSubstantive);
        Assert.True(stored.WasActedOn);
        Assert.True(stored.IsInScope);
        Assert.Equal("alice: this drops the retry count", stored.Discussion);

        var raw = await this._dbContext.CodeInsightMisses
            .Select(miss => miss.EncryptedDiscussion)
            .ToListAsync();
        Assert.All(raw, discussion => Assert.DoesNotContain("retry count", discussion, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecordMissAsync_CreatesTheAggregateForAPullRequestThatHadNoFindings()
    {
        // A review that found nothing while a human found something is exactly the case recall exists for.
        var key = NewKey();

        await this._store.RecordMissAsync(key, Miss());

        Assert.Single(await this._dbContext.CodeInsightPullRequests.ToListAsync());
        Assert.Empty(await this._store.GetFindingsForPullRequestAsync(key));
        Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
    }

    [Fact]
    public async Task RecordMissAsync_HarvestingTheSameThreadTwiceRecordsItOnce()
    {
        var key = NewKey();
        await this._store.RecordMissAsync(key, Miss());

        var second = await this._store.RecordMissAsync(key, Miss());

        Assert.False(second);
        // A crawl re-observes the same thread on every pass; harvesting it twice would double its
        // contribution to recall.
        Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
    }

    [Fact]
    public async Task GetJudgedThreadResolvedAsync_TellsNotHarvestedApartFromJudgedWhileOpen()
    {
        // Both would arrive as false if the answer were not nullable, and they call for opposite handling: one
        // needs a first judgement, the other needs the provisional one replaced when the thread resolves.
        var key = NewKey();

        Assert.Null(await this._store.GetJudgedThreadResolvedAsync(key, "thread-9"));

        await this._store.RecordMissAsync(key, Miss() with { JudgedThreadResolved = false });

        Assert.False(await this._store.GetJudgedThreadResolvedAsync(key, "thread-9"));
        Assert.Null(await this._store.GetJudgedThreadResolvedAsync(key, "thread-other"));

        // The settled value round-trips too: a mapping that turned it back into false would silently re-judge
        // every settled thread on every crawl pass.
        await this._store.RecordMissAsync(
            key,
            Miss("thread-11") with { JudgedThreadResolved = true });

        Assert.True(await this._store.GetJudgedThreadResolvedAsync(key, "thread-11"));
    }

    [Fact]
    public async Task RejudgeMissAsync_ReplacesTheVerdictAndLeavesTheHarvestAlone()
    {
        var key = NewKey();
        await this._store.RecordMissAsync(
            key,
            Miss() with { WasActedOn = false, JudgedThreadResolved = false });

        var harvested = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));

        Assert.True(
            await this._store.RejudgeMissAsync(
                key,
                Miss() with { WasActedOn = true, JudgedThreadResolved = true }));

        var rejudged = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
        Assert.True(rejudged.WasActedOn);
        Assert.True(rejudged.CountsAsMiss);
        Assert.True(rejudged.JudgedThreadResolved);

        // Re-judging replaces the verdict; it does not re-harvest, so the row keeps its identity and its
        // original harvest time.
        Assert.Equal(harvested.Id, rejudged.Id);
        Assert.Equal(harvested.HarvestedAt, rejudged.HarvestedAt);
    }

    [Fact]
    public async Task RejudgeMissAsync_StoresTheDiscussionTheNewVerdictCameFrom()
    {
        // A thread gains comments between the pass that first observed it and the one that finds it resolved,
        // and those later comments are what the re-judgement read. Keeping the shorter original text would
        // leave the row unable to account for the verdict beside it.
        var key = NewKey();
        await this._store.RecordMissAsync(key, Miss() with { Discussion = "alice: this drops the retry count" });

        await this._store.RejudgeMissAsync(
            key,
            Miss() with { Discussion = "alice: this drops the retry count\nbob: agreed, fixed in the next push" });

        var rejudged = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
        Assert.Contains("fixed in the next push", rejudged.Discussion, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task AStoredMissNeverContradictsItsOwnJudgements(bool substantive, bool actedOn, bool inScope)
    {
        // The recall count reads CountsAsMiss, so a row whose verdict disagrees with the three answers beside it
        // would move a metric that nothing else on the row accounts for. The verdict is computed from them and
        // cannot be supplied, on the first harvest and on a re-judgement alike, and it has to follow them in
        // both directions: a thread the model decides was argued down after all has to leave the recall count,
        // not keep a verdict it earned while the thread was still open.
        var key = NewKey();
        var withheld = Miss() with
        {
            IsSubstantive = substantive,
            WasActedOn = actedOn,
            IsInScope = inScope,
        };

        await this._store.RecordMissAsync(key, withheld);

        var harvested = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
        Assert.False(harvested.CountsAsMiss);
        Assert.Equal(substantive, harvested.IsSubstantive);
        Assert.Equal(actedOn, harvested.WasActedOn);
        Assert.Equal(inScope, harvested.IsInScope);

        await this._store.RejudgeMissAsync(key, Miss() with { JudgedThreadResolved = true });

        var qualified = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
        Assert.True(qualified.CountsAsMiss);
        Assert.True(qualified.IsSubstantive);
        Assert.True(qualified.WasActedOn);
        Assert.True(qualified.IsInScope);

        await this._store.RejudgeMissAsync(key, withheld with { JudgedThreadResolved = true });

        var disqualified = Assert.Single(await this._store.GetMissesForPullRequestAsync(key));
        Assert.False(disqualified.CountsAsMiss);
        Assert.Equal(substantive, disqualified.IsSubstantive);
        Assert.Equal(actedOn, disqualified.WasActedOn);
        Assert.Equal(inScope, disqualified.IsInScope);
    }

    [Fact]
    public async Task RejudgeMissAsync_ReportsNoRowRatherThanCreatingOne()
    {
        var key = NewKey();

        Assert.False(await this._store.RejudgeMissAsync(key, Miss()));
        Assert.Empty(await this._store.GetMissesForPullRequestAsync(key));
    }

    [Fact]
    public async Task GetMissesForPullRequestAsync_ReturnsDisqualifiedThreadsToo()
    {
        // The threads that did not qualify are what make the cut-off inspectable.
        var key = NewKey();
        await this._store.RecordMissAsync(key, Miss());
        await this._store.RecordMissAsync(
            key,
            Miss("thread-10") with { IsInScope = false });

        var misses = await this._store.GetMissesForPullRequestAsync(key);

        Assert.Equal(2, misses.Count);
        Assert.Single(misses, miss => miss.CountsAsMiss);
        Assert.Single(misses, miss => !miss.CountsAsMiss && !miss.IsInScope);
    }

    [Fact]
    public async Task PurgeExpiredAsync_RemovesEverythingCollectedUnderTheAggregate()
    {
        // Every descendant, not just the findings: an orphaned tag, disposition, miss, or sealed measurement
        // would keep counting toward metrics for a pull request that no longer exists.
        var key = NewKey();
        await this._store.MaterialiseFindingsAsync(key, JobId, "rev-1", DateTimeOffset.UtcNow, NewFindings());
        var finding = (await this._store.GetFindingsForPullRequestAsync(key)).First();
        await this._store.ApplyClassificationAsync(finding.Id, Classification("logic-error"));
        await this._store.RecordDispositionAsync(finding.Id, Disposition());
        await this._store.RecordMissAsync(key, Miss());
        await this.SealAsync(key);

        // Age the aggregate directly. Every collection call legitimately moves the retention anchor forward
        // (collecting is activity), and the anchor never moves backwards, so the clock has to be wound here.
        var aggregate = await this._dbContext.CodeInsightPullRequests.SingleAsync();
        aggregate.LastActivityAt = DateTimeOffset.UtcNow.AddDays(-40);
        await this._dbContext.SaveChangesAsync();

        await this._store.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(-30));

        Assert.Empty(await this._dbContext.CodeInsightPullRequests.ToListAsync());
        Assert.Empty(await this._dbContext.CodeInsightFindings.ToListAsync());
        Assert.Empty(await this._dbContext.CodeInsightFindingTags.ToListAsync());
        Assert.Empty(await this._dbContext.CodeInsightFindingDispositions.ToListAsync());
        Assert.Empty(await this._dbContext.CodeInsightMisses.ToListAsync());
        Assert.Empty(await this._dbContext.CodeInsightPullRequestMetrics.ToListAsync());
    }

    /// <summary>
    ///     Writes a sealed measurement for the aggregate directly. The sealer itself is exercised elsewhere;
    ///     here the row only has to exist so the purge can be asked to remove it.
    /// </summary>
    private async Task SealAsync(CodeInsightPullRequestKey key)
    {
        var aggregateId = await this._dbContext.CodeInsightPullRequests
            .Where(candidate => candidate.ClientId == key.ClientId
                                && candidate.RepositoryId == key.RepositoryId
                                && candidate.PullRequestId == key.PullRequestId)
            .Select(candidate => candidate.Id)
            .SingleAsync();

        this._dbContext.CodeInsightPullRequestMetrics.Add(
            new CodeInsightPullRequestMetric
            {
                Id = Guid.CreateVersion7(),
                CodeInsightPullRequestId = aggregateId,
                ClientId = key.ClientId,
                RepositoryId = key.RepositoryId,
                PullRequestId = key.PullRequestId,
                AddressedCount = 1,
                ResolvedCount = 1,
                Precision = 1d,
                CloseState = "Completed",
                SealedAt = DateTimeOffset.UtcNow,
                SealedOn = DateOnly.FromDateTime(DateTime.UtcNow),
            });

        await this._dbContext.SaveChangesAsync();
    }

    private static CodeInsightMissRecord Miss(string providerThreadId = "thread-9")
    {
        return new CodeInsightMissRecord(
            providerThreadId,
            "src/Service.cs",
            42,
            "alice: this drops the retry count",
            true,
            true,
            true,
            0.8,
            "test-miss");
    }

    private static CodeInsightDispositionRecord Disposition(
        CodeInsightDisposition disposition = CodeInsightDisposition.Addressed,
        CodeInsightRejectionReason? rejectionReason = null)
    {
        return new CodeInsightDispositionRecord(
            disposition,
            ThreadResolutionIntent.ClaimsFix,
            ThreadAnchorCodeChange.Changed,
            null,
            null,
            rejectionReason);
    }

    private static CodeInsightClassification Classification(params string[] coreSlugs)
    {
        return new CodeInsightClassification(
            coreSlugs,
            [],
            CodeInsightFindingLevel.Member,
            CodeInsightFindingQualifier.Missing,
            0.8,
            "test-classifier");
    }

    private static readonly Guid JobId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static CodeInsightPullRequestKey NewKey()
    {
        return new CodeInsightPullRequestKey(Guid.NewGuid(), "repo-1", 100);
    }

    private static List<CodeInsightFindingSnapshot> NewFindings()
    {
        return
        [
            new CodeInsightFindingSnapshot(
                0,
                "src/Service.cs",
                42,
                CommentSeverity.Error,
                "Null dereference",
                "Baseline",
                null,
                null,
                false,
                ReviewCommentScopeRelation.OnChangedLine,
                ReviewCommentReadGrounding.Covered,
                "thread-1",
                "comment-1",
                "gpt-5.4-mini",
                "thrifty-reviewer",
                "Process",
                "Method"),
            new CodeInsightFindingSnapshot(
                1,
                null,
                null,
                CommentSeverity.Warning,
                "The change lacks tests",
                "PrWide",
                2,
                "security",
                false,
                null,
                null,
                null,
                null),
        ];
    }

    private static ISecretProtectionCodec CreateCodec()
    {
        return new SecretProtectionCodec(new EphemeralDataProtectionProvider());
    }
}
