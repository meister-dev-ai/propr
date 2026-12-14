// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections;
using System.Reflection;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.TestSupport;
using Microsoft.Extensions.AI;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>
///     A review job in the host reads the settings of its client once, at its start. A setting that the job does not
///     apply leaves the review on the default and raises no error, so this test changes each member of the settings on
///     its own and requires the review context, the workspace request, the publication or the stored job to change with
///     it. A member that a new setting adds is covered without a change to this test: it fails until the job applies the
///     member or the member is listed below with the service that applies it.
/// </summary>
public sealed class ClientReviewSettingsReachReviewTests
{
    private static readonly Guid JobId = Guid.Parse("6f1d3c52-0d6e-4f0e-9c7e-2a8d7b1f4e01");
    private static readonly Guid ClientId = Guid.Parse("0c9e8d7f-3b2a-4c1d-8e6f-5a4b3c2d1e0f");
    private static readonly Guid PassModelId = Guid.Parse("9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d");

    /// <summary>
    ///     Members that a review job in the host does not read, each with the service that applies it. The intake copies
    ///     the grouping and the pipeline profile onto the job when it creates the job, so they reach the review through
    ///     the job and not through the settings.
    /// </summary>
    private static readonly Dictionary<string, string> AppliedOutsideTheReviewJob = new(StringComparer.Ordinal)
    {
        ["Behaviour.CommentResolutionBehavior"] = "the thread pass and the pull request synchronization",
        ["Behaviour.CodeInsightsCollectionEnabled"] = "the Code Insights collection gate",
        ["Behaviour.ReviewEveryIncrementEnabled"] = "the automatic trigger of the pull request synchronization",
        ["Behaviour.DefaultReviewPipelineProfileId"] = "the intake, which stores the profile on the job",
        ["Admission.MaxReviewsPerPullRequestPerHour"] = "the review job worker, which holds a job before it starts",
        ["Grouping.Enabled"] = "the intake, which stores the grouping on the job",
        ["Grouping.MaxInputTokens"] = "the intake, which stores the grouping on the job",
    };

    public static TheoryData<string> SettingMembers()
    {
        var data = new TheoryData<string>();
        foreach (var member in Members().Where(member => !AppliedOutsideTheReviewJob.ContainsKey(member)))
        {
            data.Add(member);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SettingMembers))]
    public async Task EverySettingMember_ChangesTheReviewJob(string member)
    {
        var baseline = await ObserveAsync(ClientReviewSettings.Default);
        var unstable = (await ObserveAsync(ClientReviewSettings.Default))
            .Where(entry => !baseline.TryGetValue(entry.Key, out var value) || !Equals(entry.Value, value))
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);

        var variant = await ObserveAsync(WithChangedMember(member));

        var changed = variant.Keys.Union(baseline.Keys)
            .Where(key => !unstable.Contains(key))
            .Where(key => !variant.TryGetValue(key, out var value) || !baseline.TryGetValue(key, out var original) || !Equals(value, original))
            .ToList();
        Assert.True(changed.Count > 0, $"The setting {member} changes neither the review context, the workspace, the publication nor the job.");
    }

    [Fact]
    public void MembersAppliedOutsideTheReviewJob_AreMembersOfTheSettings()
    {
        Assert.Empty(AppliedOutsideTheReviewJob.Keys.Except(Members()));
    }

    /// <summary>Every member of a group of the settings, named as group and member.</summary>
    private static IEnumerable<string> Members()
    {
        return Constructor(typeof(ClientReviewSettings)).GetParameters()
            .SelectMany(group => Constructor(group.ParameterType).GetParameters().Select(member => $"{group.Name}.{member.Name}"));
    }

    private static ConstructorInfo Constructor(Type type)
    {
        return type.GetConstructors().Single();
    }

    private static ClientReviewSettings WithChangedMember(string member)
    {
        var parts = member.Split('.');
        return (ClientReviewSettings)Rebuild(
            ClientReviewSettings.Default,
            parts[0],
            (_, group) => Rebuild(group!, parts[1], (parameter, current) => ChangedValue(member, parameter.ParameterType, current)));
    }

    /// <summary>Builds a copy of a record through its constructor, with one constructor argument replaced.</summary>
    private static object Rebuild(object source, string parameterName, Func<ParameterInfo, object?, object?> replace)
    {
        var constructor = Constructor(source.GetType());
        var arguments = constructor.GetParameters()
            .Select(parameter =>
            {
                var value = source.GetType()
                    .GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!
                    .GetValue(source);
                return parameter.Name == parameterName ? replace(parameter, value) : value;
            })
            .ToArray();
        return constructor.Invoke(arguments);
    }

    /// <summary>
    ///     A value that differs from the default and that the review below can show. The severity and the risk are the
    ///     highest values, so the findings of the review fall below them; the destination map keeps the type of one
    ///     finding off the pull request.
    /// </summary>
    private static object ChangedValue(string member, Type type, object? current)
    {
        if (current is null)
        {
            return type == typeof(int?) ? 1 : "changed-setting";
        }

        return current switch
        {
            bool flag => !flag,
            string => "changed-setting",
            CommentSeverity => CommentSeverity.Error,
            FindingRiskSeverity => FindingRiskSeverity.High,
            Enum value => Enum.GetValues(value.GetType()).Cast<object>().First(candidate => !Equals(candidate, value)),
            int number => number == 1 ? 2 : 1,
            IReadOnlyList<ReviewPassSpec> => new[] { new ReviewPassSpec(PassModelId, "security") },
            IReadOnlyList<CommentSeverity> => Enum.GetValues<CommentSeverity>(),
            IReadOnlyDictionary<string, FindingPostDestination> => new Dictionary<string, FindingPostDestination>(StringComparer.Ordinal)
            {
                [FindingTypeTaxonomy.LogicError] = FindingPostDestination.ReviewOnly,
            },
            _ => throw new NotSupportedException($"Add a changed value for the setting {member} of type {current.GetType()}."),
        };
    }

    /// <summary>
    ///     Runs one review job under the settings and returns what the job handed to the services it calls: the number of
    ///     calls of each method and the scalar members and collection sizes of each argument.
    /// </summary>
    private static async Task<Dictionary<string, object?>> ObserveAsync(ClientReviewSettings settings)
    {
        var job = new ReviewJob(JobId, ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));

        var clients = Substitute.For<IClientRegistry>();
        clients.GetReviewSettingsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(settings);
        clients.GetScmCommentPostingEnabledAsync(ClientId, Arg.Any<CancellationToken>()).Returns(settings.Publication.ScmCommentPostingEnabled);
        var reviewer = new ReviewerIdentity(job.ProviderHost, "reviewer", "reviewer", "reviewer", false);
        clients.GetReviewerIdentityAsync(ClientId, job.ProviderHost, Arg.Any<CancellationToken>()).Returns(reviewer);
        clients.GetEffectiveReviewerIdentityAsync(ClientId, job.ProviderHost, Arg.Any<CancellationToken>()).Returns(reviewer);

        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);

        var observed = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["jobs"] = jobs,
            ["workspace"] = ReviewOrchestrationServiceBuilder.PreparedWorkspaces(),
            ["fileReview"] = FileReview(),
            ["tools"] = ContextTools(),
            ["publication"] = Publication(),
            ["threadStatus"] = ThreadStatusWriter(),
            ["threadReply"] = ThreadReplyPublisher(),
            ["admissionNotice"] = Substitute.For<IReviewAdmissionNotice>(),
        };

        var providers = LocalScmPolicies.CreateRuntimeSubstitute();
        providers.GetCodeReviewPublicationService(Arg.Any<ScmProvider>()).Returns((ICodeReviewPublicationService)observed["publication"]);
        providers.GetReviewAssignmentService(Arg.Any<ScmProvider>()).Returns(Substitute.For<IReviewAssignmentService>());
        providers.GetReviewThreadStatusWriter(Arg.Any<ScmProvider>()).Returns((IReviewThreadStatusWriter)observed["threadStatus"]);
        providers.GetReviewThreadReplyPublisher(Arg.Any<ScmProvider>()).Returns((IReviewThreadReplyPublisher)observed["threadReply"]);

        var service = new ReviewOrchestrationServiceBuilder
        {
            Jobs = jobs,
            PrFetcher = PullRequests(),
            ProviderRegistry = providers,
            ClientRegistry = clients,
            PrScanRepository = Substitute.For<IReviewPrScanRepository>(),
            ReviewContextToolsFactory = (IReviewContextToolsFactory)observed["tools"],
            InstructionFetcher = Substitute.For<IRepositoryInstructionFetcher>(),
            ExclusionFetcher = NoExclusions(),
            AiRuntimeResolver = AiConnectionTestFactory.CreateChatRuntimeResolver(),
            FileByFileReviewOrchestrator = (IFileByFileReviewOrchestrator)observed["fileReview"],
            WorkspaceManager = (IReviewRepositoryWorkspaceManager)observed["workspace"],
            AdmissionNotice = (IReviewAdmissionNotice)observed["admissionNotice"],
        }.Build();

        await service.ProcessAsync(job, CancellationToken.None);

        var observation = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, substitute) in observed)
        {
            foreach (var call in substitute.ReceivedCalls())
            {
                var method = $"{name}.{call.GetMethodInfo().Name}";
                observation[method] = (int)(observation.GetValueOrDefault(method) ?? 0) + 1;
                var arguments = call.GetArguments();
                for (var index = 0; index < arguments.Length; index++)
                {
                    foreach (var (key, value) in Describe(arguments[index], $"{method}.{index}"))
                    {
                        observation[key] = value;
                    }
                }
            }
        }

        return observation;
    }

    /// <summary>The scalar members and collection sizes of a value that ProPR defines.</summary>
    private static IEnumerable<KeyValuePair<string, object?>> Describe(object? value, string prefix)
    {
        if (value is null || IsScalar(value.GetType()))
        {
            return [KeyValuePair.Create(prefix, value)];
        }

        if (value.GetType().Namespace?.StartsWith("MeisterDev.ProPR", StringComparison.Ordinal) != true)
        {
            return [];
        }

        return value.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0)
            .Select(property => KeyValuePair.Create($"{prefix}.{property.Name}", Summarize(property.GetValue(value))));
    }

    private static object? Summarize(object? value)
    {
        return value switch
        {
            null => null,
            _ when IsScalar(value.GetType()) => value,
            string text => text,
            IEnumerable sequence => sequence.Cast<object?>().Count(),
            _ => value.GetType().Name,
        };
    }

    private static bool IsScalar(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(decimal) ||
               underlying == typeof(Guid);
    }

    /// <summary>Three findings: one on a changed line, one outside the change and one suggestion.</summary>
    private static ReviewResult Findings()
    {
        return new ReviewResult(
            "Summary.",
            new List<ReviewComment>
            {
                new("src/A.cs", 1, CommentSeverity.Warning, "The guard misses the empty input.")
                {
                    ScopeRelation = ReviewCommentScopeRelation.OnChangedLine,
                    RiskAssessment = new FindingRiskAssessment(
                        FindingImpact.Low, FindingLikelihood.Unlikely, "One request fails.", "Only this input reaches it.", "review_model",
                        FindingRiskAssessment.CurrentRubricVersion),
                    FindingClassification = new FindingTypeClassification(
                        [FindingTypeTaxonomy.LogicError], [], null, null, null, FindingTypeTaxonomy.Version, FindingTypeClassification.ReviewSource),
                },
                new("src/A.cs", 9, CommentSeverity.Info, "The older loop copies the list.")
                {
                    ScopeRelation = ReviewCommentScopeRelation.OutsideChange,
                },
                new("src/B.cs", 1, CommentSeverity.Suggestion, "Name the constant."),
            }.AsReadOnly());
    }

    private static IFileByFileReviewOrchestrator FileReview()
    {
        var orchestrator = Substitute.For<IFileByFileReviewOrchestrator>();
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(), Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>(), Arg.Any<IChatClient?>())
            .Returns(_ => Findings());
        return orchestrator;
    }

    private static IPullRequestFetcher PullRequests()
    {
        const string Diff = "@@ -1,2 +1,4 @@\n line\n+added one\n+added two\n line\n";
        var fetcher = Substitute.For<IPullRequestFetcher>();
        fetcher.FetchRefAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new PullRequestRef("feature/x", "main", PrStatus.Active));
        fetcher.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewRevision?>(), Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(_ => new PullRequest(
                "https://dev.azure.com/org", "proj", "repo", "repo", 1, 1, "Test PR", null, "feature/x", "main",
                new List<ChangedFile>
                {
                    new("src/A.cs", ChangeType.Edit, "line\nadded one\nadded two\nline\n", Diff),
                    new("src/B.cs", ChangeType.Edit, "line\nadded one\nadded two\nline\n", Diff),
                }.AsReadOnly()));
        return fetcher;
    }

    private static IReviewContextToolsFactory ContextTools()
    {
        var factory = Substitute.For<IReviewContextToolsFactory>();
        factory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        return factory;
    }

    private static IRepositoryExclusionFetcher NoExclusions()
    {
        var fetcher = Substitute.For<IRepositoryExclusionFetcher>();
        fetcher.FetchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(ReviewExclusionRules.Empty);
        return fetcher;
    }

    /// <summary>A publication that posts every comment it receives as a thread of its own.</summary>
    private static ICodeReviewPublicationService Publication()
    {
        var publication = Substitute.For<ICodeReviewPublicationService>();
        publication.Provider.Returns(ScmProvider.AzureDevOps);
        publication.PublishReviewAsync(
                Arg.Any<Guid>(), Arg.Any<CodeReviewRef>(), Arg.Any<ReviewRevision>(), Arg.Any<ReviewResult>(), Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPublicationContext?>())
            .Returns(call =>
            {
                var result = call.Arg<ReviewResult>();
                return ReviewCommentPostingDiagnosticsDto.Empty(result.Comments.Count) with
                {
                    PostedComments = result.Comments
                        .Select((comment, index) => new PostedReviewCommentRef($"c{index}", $"thread-{index}", comment.FilePath!, comment.LineNumber ?? 0))
                        .ToList(),
                };
            });
        return publication;
    }

    private static IReviewThreadStatusWriter ThreadStatusWriter()
    {
        var writer = Substitute.For<IReviewThreadStatusWriter>();
        writer.Provider.Returns(ScmProvider.AzureDevOps);
        return writer;
    }

    private static IReviewThreadReplyPublisher ThreadReplyPublisher()
    {
        var publisher = Substitute.For<IReviewThreadReplyPublisher>();
        publisher.Provider.Returns(ScmProvider.AzureDevOps);
        return publisher;
    }
}
