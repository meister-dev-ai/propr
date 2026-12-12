// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.CodeInsights.Contracts;

/// <summary>Records completion of a full provider thread enumeration, including an empty enumeration.</summary>
public interface ICodeInsightHarvestCoverageRecorder
{
    Task<CodeInsightEvidenceAcknowledgment> RecordAcknowledgedAsync(
        CodeInsightPullRequestKey key, string providerScope, bool allHumanThreadsResolved, DateTimeOffset observedAt, CancellationToken ct = default)
    {
        return Task.FromResult(new CodeInsightEvidenceAcknowledgment(false));
    }

    async Task<CodeInsightEvidenceAcknowledgment> RecordCurrentAcknowledgedAsync(
        CodeInsightPullRequestKey key, string providerScope, bool allHumanThreadsResolved, DateTimeOffset observedAt,
        CancellationToken ct = default, bool enumerationComplete = true)
    {
        await this.RecordAsync(key, providerScope, allHumanThreadsResolved, observedAt, ct, enumerationComplete);
        return new CodeInsightEvidenceAcknowledgment(false);
    }

    Task RecordAsync(
        CodeInsightPullRequestKey key, string providerScope, bool allHumanThreadsResolved, DateTimeOffset observedAt, CancellationToken ct = default,
        bool enumerationComplete = true);
}
