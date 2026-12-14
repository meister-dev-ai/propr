// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace MeisterDev.ProPR.Infrastructure.Data;

/// <summary>EF Core database context for MeisterDev.ProPR.</summary>
public sealed class MeisterProPRDbContext(DbContextOptions<MeisterProPRDbContext> options) : DbContext(options)
{
    /// <summary>Registered clients table.</summary>
    public DbSet<DiscussionObservationFenceState> DiscussionObservationFences => this.Set<DiscussionObservationFenceState>();

    public DbSet<DiscussionSynchronizationState> DiscussionSynchronizationStates => this.Set<DiscussionSynchronizationState>();

    public DbSet<ClientRecord> Clients => this.Set<ClientRecord>();

    /// <summary>Bounded discovery observations and client-scoped page generations.</summary>
    public DbSet<ClientPullRequestOverviewCacheRecord> ClientPullRequestOverviewCache => this.Set<ClientPullRequestOverviewCacheRecord>();

    /// <summary>Tenant boundaries for sign-in policy and tenant administration.</summary>
    public DbSet<TenantRecord> Tenants => this.Set<TenantRecord>();

    /// <summary>Crawl configurations table.</summary>
    public DbSet<CrawlConfigurationRecord> CrawlConfigurations => this.Set<CrawlConfigurationRecord>();

    /// <summary>Client-scoped SCM provider connections.</summary>
    public DbSet<ClientScmConnectionRecord> ClientScmConnections => this.Set<ClientScmConnectionRecord>();

    /// <summary>Client-scoped provider scope selections.</summary>
    public DbSet<ClientScmScopeRecord> ClientScmScopes => this.Set<ClientScmScopeRecord>();

    /// <summary>Configured provider reviewer identities.</summary>
    public DbSet<ClientReviewerIdentityRecord> ClientReviewerIdentities => this.Set<ClientReviewerIdentityRecord>();

    /// <summary>Ordered per-client review-pass list entries.</summary>
    public DbSet<ClientReviewPassRecord> ClientReviewPasses => this.Set<ClientReviewPassRecord>();

    /// <summary>Per-client mappings from an internal AI purpose to a named logical model.</summary>
    public DbSet<ClientPurposeLogicalModelRecord> ClientPurposeLogicalModels => this.Set<ClientPurposeLogicalModelRecord>();

    /// <summary>Review jobs table.</summary>
    public DbSet<ReviewJob> ReviewJobs => this.Set<ReviewJob>();

    /// <summary>Immutable completed-review usage facts for tenant machine export.</summary>
    public DbSet<CompletedReviewUsageSnapshot> CompletedReviewUsageSnapshots => this.Set<CompletedReviewUsageSnapshot>();

    /// <summary>Per-file results of a review job.</summary>
    public DbSet<ReviewFileResult> ReviewFileResults => this.Set<ReviewFileResult>();

    /// <summary>Enrolled review executors.</summary>
    public DbSet<ReviewRunner> ReviewRunners => this.Set<ReviewRunner>();

    /// <summary>Operator-issued invitations for a host to enroll as a runner.</summary>
    public DbSet<RunnerRegistrationToken> RunnerRegistrationTokens => this.Set<RunnerRegistrationToken>();

    /// <summary>Batches of executor output the control plane has already applied.</summary>
    public DbSet<RunnerIngestReceipt> RunnerIngestReceipts => this.Set<RunnerIngestReceipt>();

    /// <summary>Mention reply jobs table.</summary>
    public DbSet<MentionReplyJob> MentionReplyJobs => this.Set<MentionReplyJob>();

    /// <summary>Mention project scan watermarks table.</summary>
    public DbSet<MentionProjectScan> MentionProjectScans => this.Set<MentionProjectScan>();

    /// <summary>Mention per-PR scan watermarks table.</summary>
    public DbSet<MentionPrScan> MentionPrScans => this.Set<MentionPrScan>();

    /// <summary>Review PR scan watermarks table (one row per client+repository+PR).</summary>
    public DbSet<ReviewPrScan> ReviewPrScans => this.Set<ReviewPrScan>();

    /// <summary>Per-thread reply watermarks within a review PR scan.</summary>
    public DbSet<ReviewPrScanThread> ReviewPrScanThreads => this.Set<ReviewPrScanThread>();

    /// <summary>Thread passes over a pull request's reviewer-owned comment threads.</summary>
    public DbSet<ThreadPassJob> ThreadPassJobs => this.Set<ThreadPassJob>();

    /// <summary>Threads a pass has acted on, keyed by the comment count that made each due.</summary>
    public DbSet<ThreadPassHandledThread> ThreadPassHandledThreads => this.Set<ThreadPassHandledThread>();

    /// <summary>Pull requests blocked from review processing (one row per client+PR identity).</summary>
    public DbSet<BlockedPullRequest> BlockedPullRequests => this.Set<BlockedPullRequest>();

    /// <summary>Review job protocol records (one per job attempt).</summary>
    public DbSet<ReviewJobProtocol> ReviewJobProtocols => this.Set<ReviewJobProtocol>();

    /// <summary>Individual step events within a review job protocol.</summary>
    public DbSet<ProtocolEvent> ProtocolEvents => this.Set<ProtocolEvent>();

    /// <summary>Application users.</summary>
    public DbSet<AppUserRecord> AppUsers => this.Set<AppUserRecord>();

    /// <summary>Tenant-scoped user memberships.</summary>
    public DbSet<TenantMembershipRecord> TenantMemberships => this.Set<TenantMembershipRecord>();

    /// <summary>Tenant-owned external sign-in provider configurations.</summary>
    public DbSet<TenantSsoProviderRecord> TenantSsoProviders => this.Set<TenantSsoProviderRecord>();

    /// <summary>Tenant-scoped external identity links.</summary>
    public DbSet<ExternalIdentityRecord> ExternalIdentities => this.Set<ExternalIdentityRecord>();

    /// <summary>The one-time values of external sign-ins that ProPR accepted, kept until they expire.</summary>
    public DbSet<ExternalSignInRedemptionRecord> ExternalSignInRedemptions => this.Set<ExternalSignInRedemptionRecord>();

    /// <summary>The accounts that a hosting platform provisioned, by the issuer and the subject of the person.</summary>
    public DbSet<ProvisionedUserRecord> ProvisionedUsers => this.Set<ProvisionedUserRecord>();

    /// <summary>Tenant administration audit history.</summary>
    public DbSet<TenantAuditEntryRecord> TenantAuditEntries => this.Set<TenantAuditEntryRecord>();

    /// <summary>Time-bound elevations of platform administrators into the content of one tenant or one client.</summary>
    public DbSet<PlatformAdminElevationRecord> PlatformAdminElevations => this.Set<PlatformAdminElevationRecord>();

    /// <summary>Per-client role assignments for users.</summary>
    public DbSet<UserClientRoleRecord> UserClientRoles => this.Set<UserClientRoleRecord>();

    /// <summary>User-generated Personal Access Tokens.</summary>
    public DbSet<UserPatRecord> UserPats => this.Set<UserPatRecord>();

    /// <summary>Personal source-control tokens of users, used to comment with the user's own account.</summary>
    public DbSet<UserScmCredentialRecord> UserScmCredentials => this.Set<UserScmCredentialRecord>();

    /// <summary>The repositories selected for personal source-control tokens.</summary>
    public DbSet<UserScmCredentialRepositoryRecord> UserScmCredentialRepositories => this.Set<UserScmCredentialRepositoryRecord>();

    /// <summary>The state of the pull request index per client.</summary>
    public DbSet<PullRequestIndexClientRecord> PullRequestIndexClients => this.Set<PullRequestIndexClientRecord>();

    /// <summary>The repositories per client whose pull requests the index lists.</summary>
    public DbSet<PullRequestIndexSourceRecord> PullRequestIndexSources => this.Set<PullRequestIndexSourceRecord>();

    /// <summary>The pull requests of the index.</summary>
    public DbSet<PullRequestIndexEntryRecord> PullRequestIndexEntries => this.Set<PullRequestIndexEntryRecord>();

    /// <summary>The repositories that administrators selected for the pull request list.</summary>
    public DbSet<PullRequestListRepositoryRecord> PullRequestListRepositories => this.Set<PullRequestListRepositoryRecord>();

    /// <summary>The temporary copies of pull requests that the PR view read live.</summary>
    public DbSet<PullRequestViewCopyRecord> PullRequestViewCopies => this.Set<PullRequestViewCopyRecord>();

    /// <summary>The encrypted parts of the temporary copies.</summary>
    public DbSet<PullRequestViewCopyPartRecord> PullRequestViewCopyParts => this.Set<PullRequestViewCopyPartRecord>();

    /// <summary>The named filter sets of the Pull Requests tab of the users.</summary>
    public DbSet<PullRequestFilterSetRecord> PullRequestFilterSets => this.Set<PullRequestFilterSetRecord>();

    /// <summary>The files that users marked as reviewed in the PR view.</summary>
    public DbSet<PullRequestReviewMarkRecord> PullRequestReviewMarks => this.Set<PullRequestReviewMarkRecord>();

    /// <summary>The comments that users collected for reviews of pull requests.</summary>
    public DbSet<PullRequestReviewDraftRecord> PullRequestReviewDrafts => this.Set<PullRequestReviewDraftRecord>();

    /// <summary>The pull requests whose automatic reviews a user suppressed by stopping their review.</summary>
    public DbSet<PullRequestReviewSuppressionRecord> PullRequestReviewSuppressions => this.Set<PullRequestReviewSuppressionRecord>();

    /// <summary>The configured models that clients allow for chat and for other uses.</summary>
    public DbSet<ClientAiModelUseRecord> ClientAiModelUses => this.Set<ClientAiModelUseRecord>();

    /// <summary>The chat scope modes of the clients.</summary>
    public DbSet<ClientChatSettingsRecord> ClientChatSettings => this.Set<ClientChatSettingsRecord>();

    /// <summary>The selected SCM scopes, repositories and ProCursor sources of the chat scopes of the clients.</summary>
    public DbSet<ClientChatScopeEntryRecord> ClientChatScopeEntries => this.Set<ClientChatScopeEntryRecord>();

    /// <summary>The instructions, skills and agents for the chat, owned by tenants and clients.</summary>
    public DbSet<AiDefinitionRecord> AiDefinitions => this.Set<AiDefinitionRecord>();

    /// <summary>The saved versions of the instructions, skills and agents.</summary>
    public DbSet<AiDefinitionVersionRecord> AiDefinitionVersions => this.Set<AiDefinitionVersionRecord>();

    /// <summary>The skills and agents of the tenants that clients switched off.</summary>
    public DbSet<ClientAiDefinitionExclusionRecord> ClientAiDefinitionExclusions => this.Set<ClientAiDefinitionExclusionRecord>();

    /// <summary>The chat conversations of the users in the clients.</summary>
    public DbSet<ChatConversationRecord> ChatConversations => this.Set<ChatConversationRecord>();

    /// <summary>The messages of the chat conversations.</summary>
    public DbSet<ChatMessageRecord> ChatMessages => this.Set<ChatMessageRecord>();

    /// <summary>The turns of the chat conversations.</summary>
    public DbSet<ChatTurnRecord> ChatTurns => this.Set<ChatTurnRecord>();

    /// <summary>The events of the chat turns.</summary>
    public DbSet<ChatTurnEventRecord> ChatTurnEvents => this.Set<ChatTurnEventRecord>();

    /// <summary>Tenant-bound credentials for hosted service callers.</summary>
    public DbSet<TenantMachineCredentialRecord> TenantMachineCredentials => this.Set<TenantMachineCredentialRecord>();

    /// <summary>Server-persisted refresh tokens.</summary>
    public DbSet<RefreshTokenRecord> RefreshTokens => this.Set<RefreshTokenRecord>();

    public DbSet<ExtensionAuthorizationGrantRecord> ExtensionAuthorizationGrants => this.Set<ExtensionAuthorizationGrantRecord>();

    /// <summary>Per-client AI connection configurations.</summary>
    public DbSet<AiConnectionRecord> AiConnections => this.Set<AiConnectionRecord>();

    /// <summary>Per-deployment embedding capability metadata under one AI connection.</summary>
    public DbSet<AiConnectionModelCapabilityRecord> AiConnectionModelCapabilities =>
        this.Set<AiConnectionModelCapabilityRecord>();

    /// <summary>Provider-neutral AI connection profiles.</summary>
    public DbSet<AiConnectionProfileRecord> AiConnectionProfiles => this.Set<AiConnectionProfileRecord>();

    /// <summary>Short-lived named values provider add-ins keep between the start of a flow and its completion.</summary>
    public DbSet<ProviderKeyedEntryRecord> ProviderKeyedEntries => this.Set<ProviderKeyedEntryRecord>();

    /// <summary>Machine-scoped resources held by one connection of one provider add-in at a time.</summary>
    public DbSet<ProviderResourceLeaseRecord> ProviderResourceLeases => this.Set<ProviderResourceLeaseRecord>();

    /// <summary>Runs of operator-started provider add-in actions, and the terminal state each reported.</summary>
    public DbSet<ProviderActionInvocationRecord> ProviderActionInvocations =>
        this.Set<ProviderActionInvocationRecord>();

    /// <summary>The add-in binaries a platform administrator has allowed this host to run.</summary>
    public DbSet<ProviderAddInActivationRecord> ProviderAddInActivations =>
        this.Set<ProviderAddInActivationRecord>();

    /// <summary>Configured models under provider-neutral AI connection profiles.</summary>
    public DbSet<AiConfiguredModelRecord> AiConfiguredModels => this.Set<AiConfiguredModelRecord>();

    public DbSet<AiModelCatalogEntryRecord> AiModelCatalogEntries => this.Set<AiModelCatalogEntryRecord>();

    /// <summary>AI purpose bindings under provider-neutral AI connection profiles.</summary>
    public DbSet<AiPurposeBindingRecord> AiPurposeBindings => this.Set<AiPurposeBindingRecord>();

    /// <summary>Latest verification snapshots for provider-neutral AI connection profiles.</summary>
    public DbSet<AiVerificationSnapshotRecord> AiVerificationSnapshots => this.Set<AiVerificationSnapshotRecord>();

    /// <summary>Tenant-catalog logical models (named model roles mapped to a connection + configured model).</summary>
    public DbSet<LogicalModelRecord> LogicalModels => this.Set<LogicalModelRecord>();

    /// <summary>Per-client overrides of logical models (shadow the tenant-catalog entry of the same name).</summary>
    public DbSet<LogicalModelOverrideRecord> LogicalModelOverrides => this.Set<LogicalModelOverrideRecord>();

    /// <summary>Repository-scope filters for crawl configurations.</summary>
    public DbSet<CrawlRepoFilterRecord> CrawlRepoFilters => this.Set<CrawlRepoFilterRecord>();

    /// <summary>Mention scanning configurations.</summary>
    public DbSet<MentionConfigurationRecord> MentionConfigurations => this.Set<MentionConfigurationRecord>();

    /// <summary>Repositories each mention configuration answers on.</summary>
    public DbSet<MentionRepoFilterRecord> MentionRepoFilters => this.Set<MentionRepoFilterRecord>();

    /// <summary>Webhook configurations table.</summary>
    public DbSet<WebhookConfigurationRecord> WebhookConfigurations => this.Set<WebhookConfigurationRecord>();

    /// <summary>Repository-scope filters for webhook configurations.</summary>
    public DbSet<WebhookRepoFilterRecord> WebhookRepoFilters => this.Set<WebhookRepoFilterRecord>();

    /// <summary>Durable webhook delivery-history entries.</summary>
    public DbSet<WebhookDeliveryLogEntryRecord> WebhookDeliveryLogEntries => this.Set<WebhookDeliveryLogEntryRecord>();

    /// <summary>Verified deliveries waiting to become reviews.</summary>
    public DbSet<WebhookDeliveryQueueEntryRecord> WebhookDeliveryQueue => this.Set<WebhookDeliveryQueueEntryRecord>();

    /// <summary>Append-only provider-connection operational audit entries.</summary>
    public DbSet<ProviderConnectionAuditEntryRecord> ProviderConnectionAuditEntries =>
        this.Set<ProviderConnectionAuditEntryRecord>();

    /// <summary>Installation-wide provider-family activation policy.</summary>
    public DbSet<ProviderActivationRecord> ProviderActivations => this.Set<ProviderActivationRecord>();

    /// <summary>Singleton installation edition row for Community or Commercial operation.</summary>
    public DbSet<InstallationEditionRecord> InstallationEditions => this.Set<InstallationEditionRecord>();

    /// <summary>Installation-wide override rows for premium capability state.</summary>
    public DbSet<PremiumCapabilityOverrideRecord> PremiumCapabilityOverrides => this.Set<PremiumCapabilityOverrideRecord>();

    /// <summary>Singleton row holding the license document this installation has activated.</summary>
    public DbSet<InstallationLicenseRecord> InstallationLicenses => this.Set<InstallationLicenseRecord>();

    /// <summary>Append-only record of the license activations, replacements and removals this installation made.</summary>
    public DbSet<LicenseActivationEventRecord> LicenseActivationEvents => this.Set<LicenseActivationEventRecord>();

    /// <summary>Singleton row holding the highest instant this installation has observed.</summary>
    public DbSet<InstallationObservedTimeRecord> InstallationObservedTime =>
        this.Set<InstallationObservedTimeRecord>();

    /// <summary>Singleton random identifier this installation reports itself under.</summary>
    public DbSet<LicensingIdentityRecord> LicensingIdentity => this.Set<LicensingIdentityRecord>();

    /// <summary>Singleton row holding the profile this installation has observed about the system it runs on.</summary>
    public DbSet<LicensingSystemProfileRecord> LicensingSystemProfile => this.Set<LicensingSystemProfileRecord>();

    /// <summary>Append-only record of the changes observed in this installation's stable system components.</summary>
    public DbSet<LicensingSystemProfileDriftRecord> LicensingSystemProfileDrift =>
        this.Set<LicensingSystemProfileDriftRecord>();

    /// <summary>The host names this installation has been observed running on.</summary>
    public DbSet<LicensingReplicaHostnameRecord> LicensingReplicaHostnames =>
        this.Set<LicensingReplicaHostnameRecord>();

    /// <summary>One row per calendar month and author ProPR finished work for.</summary>
    public DbSet<LicensingAuthorActivityRecord> LicensingAuthorActivity =>
        this.Set<LicensingAuthorActivityRecord>();

    /// <summary>One row per calendar month whose counted authors went above the number the license states.</summary>
    public DbSet<LicensingAuthorOverageRecord> LicensingAuthorOverage =>
        this.Set<LicensingAuthorOverageRecord>();

    /// <summary>One row per UTC day carrying the highest number of reviews seen executing at the same time.</summary>
    public DbSet<LicensingConcurrentReviewPeakRecord> LicensingConcurrentReviewPeak =>
        this.Set<LicensingConcurrentReviewPeakRecord>();

    /// <summary>Singleton random identifier this installation reports in anonymous usage statistics.</summary>
    public DbSet<UsageStatisticsIdentityRecord> UsageStatisticsIdentity => this.Set<UsageStatisticsIdentityRecord>();

    /// <summary>Singleton anonymous usage statistics preference, consent state and send history.</summary>
    public DbSet<UsageStatisticsSettingsRecord> UsageStatisticsSettings => this.Set<UsageStatisticsSettingsRecord>();

    /// <summary>Explicit ProCursor source associations for crawl configurations.</summary>
    public DbSet<CrawlConfigurationProCursorSourceRecord> CrawlConfigurationProCursorSources =>
        this.Set<CrawlConfigurationProCursorSourceRecord>();

    /// <summary>Snapshotted ProCursor source scope for queued review jobs.</summary>
    public DbSet<ReviewJobProCursorSourceScopeRecord> ReviewJobProCursorSourceScopes =>
        this.Set<ReviewJobProCursorSourceScopeRecord>();

    /// <summary>Per-client and per-crawl-config AI prompt overrides.</summary>
    public DbSet<PromptOverrideRecord> PromptOverrides => this.Set<PromptOverrideRecord>();

    /// <summary>Per-client thread memory records for semantic embedding search.</summary>
    public DbSet<ThreadMemoryRecord> ThreadMemoryRecords => this.Set<ThreadMemoryRecord>();

    /// <summary>Findings already posted on a pull request, so later increments can recognise a repeat.</summary>
    public DbSet<PostedFindingRecord> PostedFindingRecords => this.Set<PostedFindingRecord>();

    /// <summary>Configured ProCursor knowledge sources.</summary>
    public DbSet<ProCursorKnowledgeSource> ProCursorKnowledgeSources => this.Set<ProCursorKnowledgeSource>();

    /// <summary>Tracked branches configured for ProCursor knowledge sources.</summary>
    public DbSet<ProCursorTrackedBranch> ProCursorTrackedBranches => this.Set<ProCursorTrackedBranch>();

    /// <summary>Crawl-side memory lifecycle audit log (append-only).</summary>
    public DbSet<MemoryActivityLogEntry> MemoryActivityLogEntries => this.Set<MemoryActivityLogEntry>();

    /// <summary>Daily token usage aggregates per client and model.</summary>
    public DbSet<ClientTokenUsageSample> ClientTokenUsageSamples => this.Set<ClientTokenUsageSample>();

    /// <summary>Opt-in retained raw pull requests (the per-PR purge unit for retained data).</summary>
    public DbSet<RetainedPullRequest> RetainedPullRequests => this.Set<RetainedPullRequest>();

    /// <summary>Retained pull-request review threads.</summary>
    public DbSet<RetainedThread> RetainedThreads => this.Set<RetainedThread>();

    /// <summary>Retained pull-request thread comments (comment body encrypted at rest).</summary>
    public DbSet<RetainedThreadComment> RetainedThreadComments => this.Set<RetainedThreadComment>();

    /// <summary>Retained per-file unified diffs (diff text encrypted at rest).</summary>
    public DbSet<RetainedFileDiff> RetainedFileDiffs => this.Set<RetainedFileDiff>();

    /// <summary>Provenance rows mapping posted provider comments back to the review job that posted them.</summary>
    public DbSet<PostedCommentOrigin> PostedCommentOrigins => this.Set<PostedCommentOrigin>();

    /// <summary>Budget cap-reached transitions, the queryable contract for a notification/alerting capability.</summary>
    public DbSet<BudgetEvent> BudgetEvents => this.Set<BudgetEvent>();

    /// <summary>Manual spend resets: each row grants a period extra allowance and records who granted it.</summary>
    public DbSet<BudgetSpendReset> BudgetSpendResets => this.Set<BudgetSpendReset>();

    /// <summary>Usage reports kept for a registered execution authority, appended in sequence.</summary>
    public DbSet<AiUsageReportRecord> AiUsageReports => this.Set<AiUsageReportRecord>();

    /// <summary>Code-insight pull requests (the per-PR purge unit for collected quality facts).</summary>
    public DbSet<CodeInsightPullRequest> CodeInsightPullRequests => this.Set<CodeInsightPullRequest>();

    /// <summary>Durable code-insight finding records with stable surrogate ids (message encrypted at rest).</summary>
    public DbSet<CodeInsightFinding> CodeInsightFindings => this.Set<CodeInsightFinding>();

    /// <summary>Per-client custom finding-type tags, on top of the fixed core taxonomy.</summary>
    public DbSet<CodeInsightCustomTag> CodeInsightCustomTags => this.Set<CodeInsightCustomTag>();

    /// <summary>Type tags assigned to code-insight findings, each either a core type or a client's custom tag.</summary>
    public DbSet<CodeInsightFindingTag> CodeInsightFindingTags => this.Set<CodeInsightFindingTag>();

    /// <summary>Human-authored threads harvested as things ProPR missed (discussion encrypted at rest).</summary>
    public DbSet<CodeInsightMiss> CodeInsightMisses => this.Set<CodeInsightMiss>();

    public DbSet<CodeInsightHumanConcern> CodeInsightHumanConcerns => this.Set<CodeInsightHumanConcern>();
    public DbSet<CodeInsightModelConcernEvidence> CodeInsightModelConcernEvidence => this.Set<CodeInsightModelConcernEvidence>();

    /// <summary>Source eligibility observations retained before human classification completes.</summary>
    public DbSet<CodeInsightThreadEligibility> CodeInsightThreadEligibility => this.Set<CodeInsightThreadEligibility>();

    /// <summary>Daily projected counts of findings, core types, and outcomes at the finest finding scope.</summary>
    public DbSet<CodeInsightDailyCount> CodeInsightDailyCounts => this.Set<CodeInsightDailyCount>();

    /// <summary>Retained joint daily count cells for current reviewer performance.</summary>
    public DbSet<CodeInsightReviewExposure> CodeInsightReviewExposures => this.Set<CodeInsightReviewExposure>();

    public DbSet<CodeInsightHarvestCoverage> CodeInsightHarvestCoverage => this.Set<CodeInsightHarvestCoverage>();
    public DbSet<CodeInsightPerformanceDirty> CodeInsightPerformanceDirty => this.Set<CodeInsightPerformanceDirty>();

    /// <summary>Joint score inputs.</summary>
    public DbSet<ReviewerPerformanceDailyCount> ReviewerPerformanceDailyCounts => this.Set<ReviewerPerformanceDailyCount>();

    /// <summary>Immutable server-captured report payloads.</summary>
    public DbSet<ReviewerPerformanceReport> ReviewerPerformanceReports => this.Set<ReviewerPerformanceReport>();

    /// <summary>Complete client membership of saved reports.</summary>
    public DbSet<ReviewerPerformanceReportClient> ReviewerPerformanceReportClients => this.Set<ReviewerPerformanceReportClient>();

    /// <summary>What became of each finding once its review thread resolved; at most one row per finding.</summary>
    public DbSet<CodeInsightFindingDisposition> CodeInsightFindingDispositions =>
        this.Set<CodeInsightFindingDisposition>();

    /// <summary>Correctness measurements sealed once per pull request at its first close.</summary>
    public DbSet<CodeInsightPullRequestMetric> CodeInsightPullRequestMetrics =>
        this.Set<CodeInsightPullRequestMetric>();

    /// <summary>
    ///     Code-insight quality-condition transitions: the queryable contract for a notification/alerting
    ///     capability. Code Insights writes them and never delivers them; no consumer has to exist.
    /// </summary>
    public DbSet<CodeInsightEvent> CodeInsightEvents => this.Set<CodeInsightEvent>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(MeisterProPRDbContext).Assembly,
            type => !type.Name.StartsWith("ProCursorIndex", StringComparison.Ordinal)
                    && !string.Equals(type.Name, "ProCursorKnowledgeChunkEntityTypeConfiguration", StringComparison.Ordinal)
                    && !string.Equals(type.Name, "ProCursorSymbolRecordEntityTypeConfiguration", StringComparison.Ordinal)
                    && !string.Equals(type.Name, "ProCursorSymbolEdgeEntityTypeConfiguration", StringComparison.Ordinal)
                    && !string.Equals(type.Name, "ProCursorTokenUsageEventEntityTypeConfiguration", StringComparison.Ordinal)
                    && !string.Equals(type.Name, "ProCursorTokenUsageRollupEntityTypeConfiguration", StringComparison.Ordinal));

        // Apply pgvector-specific configuration only when using the Npgsql provider.
        // The in-memory provider used in lightweight unit tests cannot map the Vector CLR type.
        if (this.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            modelBuilder.HasPostgresExtension("vector");
            modelBuilder.Entity<ThreadMemoryRecord>()
                .Property(r => r.EmbeddingVector)
                .HasColumnType($"vector({GetMemoryEmbeddingDimensions()})")
                .HasConversion(
                    v => new Vector(v),
                    v => v.ToArray());

            modelBuilder.Entity<PostedFindingRecord>()
                .Property(r => r.EmbeddingVector)
                .HasColumnType($"vector({GetMemoryEmbeddingDimensions()})")
                .HasConversion(
                    v => new Vector(v),
                    v => v.ToArray());
        }
    }

    // Returns the configured embedding dimension.
    // Falls back to 1536 (the production default).
    private static int GetMemoryEmbeddingDimensions()
    {
        return 1536;
    }
}
