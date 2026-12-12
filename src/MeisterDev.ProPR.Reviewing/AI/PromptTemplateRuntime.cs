// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>
///     Renders prompt templates from the shipped <c>AI/Prompts</c> tree.
/// </summary>
/// <remarks>
///     Public because the templates are not all review stages: a feature project that ships its own templates
///     into the same tree renders them through <see cref="RenderTemplateFile" /> rather than reimplementing the
///     file lookup, the partial registry and the validation pass.
/// </remarks>
public static class PromptTemplateRuntime
{
    private static readonly Lazy<PromptTemplateFileProvider> FileProvider =
        new(() => new PromptTemplateFileProvider(AppContext.BaseDirectory));

    private static readonly Lazy<PromptTemplatePartialRegistry> PartialRegistry =
        new(() => new PromptTemplatePartialRegistry(FileProvider.Value));

    private static readonly Lazy<HandlebarsPromptRenderer> Renderer = new(() => new HandlebarsPromptRenderer());
    private static readonly Lazy<PromptTemplateValidator> Validator = new(() => new PromptTemplateValidator(FileProvider.Value));

    /// <summary>
    ///     Prepares one fixed template on first use. Callers retain a finite set of these delegates; subsequent
    ///     renders use the compiled template without file reads, validation or compilation.
    /// </summary>
    internal static Lazy<Func<object?, string>> PrepareTemplateFile(string relativePath, PromptTemplateFileProvider? provider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return new Lazy<Func<object?, string>>(() =>
        {
            try
            {
                var files = provider ?? FileProvider.Value;
                var template = files.ReadTemplate(relativePath);
                var partials = new PromptTemplatePartialRegistry(files).GetPartials();
                new PromptTemplateValidator(files).ValidateTemplate(relativePath, template, partials);
                var render = Renderer.Value.Prepare(template, partials);
                return model => render(model).TrimEnd();
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"Failed to prepare prompt template '{relativePath}': {ex.Message}", ex);
            }
        });
    }

    /// <summary>Prepares a fixed stage without changing the dynamic stage-rendering path.</summary>
    internal static Lazy<Func<object?, string>> PrepareStage(string stageKey) =>
        PrepareTemplateFile(PromptTemplateCatalog.Get(stageKey).TemplateRelativePath);

    /// <summary>
    ///     Renders the template at <paramref name="relativePath" /> under the prompt root, with the shared
    ///     partials available to it.
    /// </summary>
    /// <param name="relativePath">Path under <c>AI/Prompts</c>, for example <c>code-insights/finding-type-system.hbs</c>.</param>
    /// <param name="model">The model the template is rendered against.</param>
    public static string RenderTemplateFile(string relativePath, object? model = null)
    {
        try
        {
            var template = FileProvider.Value.ReadTemplate(relativePath);
            var partials = PartialRegistry.Value.GetPartials();
            Validator.Value.ValidateTemplate(relativePath, template, partials);
            return Renderer.Value.Render(template, model, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render prompt template '{relativePath}': {ex.Message}", ex);
        }
    }

    internal static string RenderStage(string stageKey, object? model = null)
    {
        try
        {
            var template = FileProvider.Value.ReadStageTemplate(stageKey);
            var partials = PartialRegistry.Value.GetPartials();
            Validator.Value.ValidateTemplate(stageKey, template, partials);
            return Renderer.Value.Render(template, model, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render prompt stage '{stageKey}': {ex.Message}", ex);
        }
    }

    internal static string ReadSharedPartial(string partialName)
    {
        try
        {
            return FileProvider.Value.ReadSharedPartial(partialName);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to read prompt shared partial '{partialName}': {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Renders the <c>agentic-loop-guidance</c> shared partial with the given
    ///     <paramref name="assertiveCertaintyGate" /> and <paramref name="designReviewScope" /> flags,
    ///     so that <c>{{#if assertiveCertaintyGate}}</c> and <c>{{#if designReviewScope}}</c> blocks
    ///     resolve correctly before the guidance text is embedded into the global system prompt via
    ///     triple-mustache.
    /// </summary>
    /// <summary>
    ///     Renders the <c>output-language</c> shared partial for the given BCP 47 language tag. Every prompt that
    ///     emits reviewer-facing prose appends this one fragment, so all of them state the same rule.
    /// </summary>
    internal static string RenderOutputLanguage(string languageTag)
    {
        try
        {
            var template = FileProvider.Value.ReadSharedPartial("output-language");
            var partials = PartialRegistry.Value.GetPartials();
            return Renderer.Value.Render(template, new { outputLanguage = languageTag }, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render output-language partial: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Renders the <c>developer-reply</c> shared partial, which a thread evaluation appends when the thread
    ///     carries a reply nobody has answered yet. It states that the evaluation is being shown a code change
    ///     and a person's words together, and that both are owed an answer.
    /// </summary>
    internal static string RenderDeveloperReply()
    {
        try
        {
            var template = FileProvider.Value.ReadSharedPartial("developer-reply");
            var partials = PartialRegistry.Value.GetPartials();
            return Renderer.Value.Render(template, null, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render developer-reply partial: {ex.Message}", ex);
        }
    }

    /// <summary>Renders the rule for an answer to a developer when the code of the thread is part of the prompt.</summary>
    internal static string RenderReplyWithCode()
    {
        try
        {
            var template = FileProvider.Value.ReadSharedPartial("reply-with-code");
            var partials = PartialRegistry.Value.GetPartials();
            return Renderer.Value.Render(template, null, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render reply-with-code partial: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Renders the <c>cross-file-evidence</c> shared partial, which states that a thread evaluation has
    ///     been supplied with one file out of several and how to request another.
    ///     <paramref name="finalRound" /> selects the wording for the call following such a request, where a
    ///     further request has no effect.
    /// </summary>
    internal static string RenderCrossFileEvidence(bool finalRound)
    {
        try
        {
            var template = FileProvider.Value.ReadSharedPartial("cross-file-evidence");
            var partials = PartialRegistry.Value.GetPartials();
            return Renderer.Value.Render(template, new { finalRound }, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render cross-file-evidence partial: {ex.Message}", ex);
        }
    }

    internal static string RenderAgenticLoopGuidance(bool assertiveCertaintyGate, bool designReviewScope)
    {
        try
        {
            var template = FileProvider.Value.ReadSharedPartial("agentic-loop-guidance");
            var partials = PartialRegistry.Value.GetPartials();
            return Renderer.Value.Render(template, new { assertiveCertaintyGate, designReviewScope }, partials).TrimEnd();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Failed to render agentic-loop-guidance partial: {ex.Message}", ex);
        }
    }
}
