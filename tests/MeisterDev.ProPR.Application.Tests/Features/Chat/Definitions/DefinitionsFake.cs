// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;

/// <summary>Definitions in memory for the tests of the turns. A test that changes a definition keeps its earlier versions.</summary>
internal sealed class DefinitionsFake
{
    private readonly HashSet<Guid> _excluded = [];
    private readonly List<AiDefinitionSummary> _definitions = [];
    private readonly Dictionary<AiDefinitionVersionReference, (AiDefinitionOwnerKind Owner, AiDefinitionContent Content)> _versions = [];

    public DefinitionsFake()
    {
        this.Store = Substitute.For<IAiDefinitionStore>();
        this.Store.ListAsync(Arg.Any<AiDefinitionOwner>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            [
                .. this._definitions.Select(definition => definition with { Available = !this._excluded.Contains(definition.Id) })
                    .OrderBy(definition => definition.Kind).ThenBy(definition => definition.Owner),
            ]);
        this.Store.ListExcludedAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => this._excluded);
        this.Store.FindVersionAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => this.Content(new AiDefinitionVersionReference(call.ArgAt<Guid>(0), call.ArgAt<int>(1))));
        this.Store.ReadVersionsAsync(Arg.Any<IReadOnlyList<AiDefinitionVersionReference>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            [
                .. from reference in call.ArgAt<IReadOnlyList<AiDefinitionVersionReference>>(0)
                where this._versions.ContainsKey(reference)
                let stored = this._versions[reference]
                select new AiDefinitionVersion(
                    reference,
                    stored.Owner,
                    stored.Content with { Text = call.ArgAt<bool>(1) ? stored.Content.Text : string.Empty, Files = [] },
                    stored.Content.Files.Count),
            ]);
        this.Store.ListFilePathsAsync(Arg.Any<AiDefinitionVersionReference>(), Arg.Any<CancellationToken>())
            .Returns(call => [.. this.Content(call.ArgAt<AiDefinitionVersionReference>(0))?.Files.Select(file => file.Path) ?? []]);
        this.Store.ReadFileAsync(Arg.Any<AiDefinitionVersionReference>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => this.Content(call.ArgAt<AiDefinitionVersionReference>(0))?.Files.FirstOrDefault(file => file.Path == call.ArgAt<string>(1))?.Text);
    }

    public IAiDefinitionStore Store { get; }

    public ChatDefinitionCatalog Catalog(bool aiTasks = true) => new(this.Store, CapabilityService(aiTasks: aiTasks));

    public Guid Instruction(
        string name, AiDefinitionOwnerKind owner = AiDefinitionOwnerKind.Client, string? text = null, params ChatRepository[] repositories) =>
        this.Add(AiDefinitionKind.Instruction, owner, new AiDefinitionContent(name, string.Empty, text ?? $"Text of {name}", repositories, null, []));

    public Guid Skill(string name, AiDefinitionOwnerKind owner = AiDefinitionOwnerKind.Client, string? text = null, params AiDefinitionFile[] files) =>
        this.Add(AiDefinitionKind.Skill, owner, new AiDefinitionContent(name, $"Description of {name}", text ?? $"Text of {name}", [], null, files));

    public Guid Agent(
        string name,
        IReadOnlyList<ChatToolGroup>? tools = null,
        IReadOnlyList<Guid>? skills = null,
        Guid? modelId = null,
        string? reasoningLevel = null) =>
        this.Add(
            AiDefinitionKind.Agent,
            AiDefinitionOwnerKind.Client,
            new AiDefinitionContent(
                name,
                $"Description of {name}",
                $"Text of {name}",
                [],
                new AiAgentSettings(
                    tools ?? [ChatToolGroup.PullRequests, ChatToolGroup.Repositories, ChatToolGroup.ProCursor],
                    skills is null ? AiAgentSkillMode.All : AiAgentSkillMode.Selected,
                    skills ?? [],
                    modelId,
                    reasoningLevel),
                []));

    /// <summary>Saves a new text of a definition as its next version.</summary>
    public void Change(Guid id, string text)
    {
        var index = this._definitions.FindIndex(definition => definition.Id == id);
        var current = this._definitions[index];
        var stored = this._versions[new AiDefinitionVersionReference(id, current.Version)];
        this._definitions[index] = current with { Version = current.Version + 1 };
        this._versions[new AiDefinitionVersionReference(id, current.Version + 1)] = stored with { Content = stored.Content with { Text = text } };
    }

    public void Disable(Guid id)
    {
        var index = this._definitions.FindIndex(definition => definition.Id == id);
        this._definitions[index] = this._definitions[index] with { Enabled = false };
    }

    public void SwitchOff(Guid id) => this._excluded.Add(id);

    public void Delete(Guid id)
    {
        this._definitions.RemoveAll(definition => definition.Id == id);
        foreach (var reference in this._versions.Keys.Where(reference => reference.Id == id).ToList())
        {
            this._versions.Remove(reference);
        }
    }

    private Guid Add(AiDefinitionKind kind, AiDefinitionOwnerKind owner, AiDefinitionContent content)
    {
        var id = Guid.NewGuid();
        this._definitions.Add(
            new AiDefinitionSummary(id, owner, kind, content.Name, content.Description, true, true, 1, 1, content.Files.Count, DateTimeOffset.UnixEpoch, null));
        this._versions[new AiDefinitionVersionReference(id, 1)] = (owner, content);
        return id;
    }

    private AiDefinitionContent? Content(AiDefinitionVersionReference reference) =>
        this._versions.TryGetValue(reference, out var stored) ? stored.Content : null;
}
