// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

internal sealed record FileReviewGroup(IReadOnlyList<ChangedFile> Files, int EstimatedDiffTokens);

internal sealed class FileReviewGroupPlanner(IStructuralCodeAnalyzer? analyzer, int maxStructuralParseBytes = int.MaxValue)
{
    public async Task<IReadOnlyList<FileReviewGroup>> PlanAsync(
        IReadOnlyList<ChangedFile> pendingFiles,
        int diffTokenBudget,
        Func<ChangedFile, int> estimateDiffTokens,
        CancellationToken ct,
        Func<IReadOnlyList<ChangedFile>, bool>? groupFits = null,
        Func<bool>? shouldStop = null)
    {
        ct.ThrowIfCancellationRequested();
        if (shouldStop?.Invoke() == true)
        {
            return [];
        }

        var files = pendingFiles
            .DistinctBy(file => file.Path, StringComparer.Ordinal)
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
        var groupTokens = files.Select(estimateDiffTokens).ToArray();
        var parents = Enumerable.Range(0, files.Length).ToArray();

        if (analyzer is not null && diffTokenBudget > 0 && files.Length > 1)
        {
            var structures = await this.AnalyzeFilesAsync(files, ct, shouldStop);
            if (structures is null || ScoreCalls(structures, ct, shouldStop) is not { } coupling)
            {
                return [];
            }

            var members = groupFits is null ? null : files.Select(file => new[] { file }).ToArray();
            foreach (var (pair, _) in coupling.OrderByDescending(edge => edge.Value)
                         .ThenBy(edge => edge.Key.Left).ThenBy(edge => edge.Key.Right))
            {
                ct.ThrowIfCancellationRequested();
                if (shouldStop?.Invoke() == true)
                {
                    return [];
                }

                var left = FindGroup(pair.Left, parents);
                var right = FindGroup(pair.Right, parents);
                var mergedTokens = (long)groupTokens[left] + groupTokens[right];
                if (left == right || mergedTokens > diffTokenBudget)
                {
                    continue;
                }

                var first = Math.Min(left, right);
                if (members is not null)
                {
                    var merged = members[left].Concat(members[right]).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
                    if (!groupFits!(merged))
                    {
                        continue;
                    }

                    members[first] = merged;
                }

                parents[Math.Max(left, right)] = first;
                groupTokens[first] = (int)mergedTokens;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (shouldStop?.Invoke() == true)
        {
            return [];
        }

        return Enumerable.Range(0, files.Length)
            .GroupBy(index => FindGroup(index, parents))
            .Select(group => new FileReviewGroup(group.Select(index => files[index]).ToArray(), groupTokens[group.Key]))
            .ToArray();
    }

    private async Task<List<AnalyzedFile>?> AnalyzeFilesAsync(IReadOnlyList<ChangedFile> files, CancellationToken ct, Func<bool>? shouldStop)
    {
        var structures = new List<AnalyzedFile>();
        for (var index = 0; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (shouldStop?.Invoke() == true)
            {
                return null;
            }

            var file = files[index];
            if (file.IsBinary || file.ChangeType == ChangeType.Delete
                              || string.IsNullOrWhiteSpace(file.FullContent) || string.IsNullOrWhiteSpace(file.UnifiedDiff)
                              || LanguagePaths.TryResolve(file.Path) is not { } language
                              || analyzer?.CanAnalyze(file.Path) != true
                              || Encoding.UTF8.GetByteCount(file.FullContent) > maxStructuralParseBytes)
            {
                continue;
            }

            var structure = await analyzer.GetFileCallStructureAsync(new StructuralParseRequest(file.Path, language, file.FullContent, []), ct);
            structures.Add(new AnalyzedFile(index, file.Path, language, structure));
        }

        ct.ThrowIfCancellationRequested();
        return structures;
    }

    private static Dictionary<(int Left, int Right), long>? ScoreCalls(IReadOnlyList<AnalyzedFile> files, CancellationToken ct, Func<bool>? shouldStop)
    {
        var owners = new Dictionary<(SupportedLanguage Language, string? Owner, string Name), int>();
        var modulePaths = new Dictionary<string, int>(StringComparer.Ordinal);
        var moduleAliases = new Dictionary<string, int>(StringComparer.Ordinal);
        var pythonModules = new Dictionary<string, int>(StringComparer.Ordinal);
        var goPackages = new GoPackageCallTargets();
        var nonCallableExports = new Dictionary<int, IReadOnlyCollection<string>>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (shouldStop?.Invoke() == true)
            {
                return null;
            }

            var languageFamily = LanguageFamily(file.Language);
            if (languageFamily == SupportedLanguage.Go)
            {
                goPackages.Add(file.Path, file.Structure.QualifiedCallables, file.Index);
                continue;
            }

            foreach (var name in file.Structure.CallableNames)
            {
                AddUniqueOwner(owners, (languageFamily, null, name), file.Index);
            }

            foreach (var callable in file.Structure.QualifiedCallables)
            {
                AddUniqueOwner(owners, (languageFamily, callable.Owner, callable.Name), file.Index);
            }

            if (languageFamily == SupportedLanguage.JavaScript)
            {
                IndexModule(file, modulePaths, moduleAliases);
                if (file.Structure.NonCallableExports.Count > 0)
                {
                    nonCallableExports.Add(file.Index, file.Structure.NonCallableExports);
                }
            }
            else if (languageFamily == SupportedLanguage.Python)
            {
                AddUniqueOwner(pythonModules, NormalizeModulePath(file.Path), file.Index);
            }
        }

        var scores = new Dictionary<(int Left, int Right), long>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (shouldStop?.Invoke() == true)
            {
                return null;
            }

            var languageFamily = LanguageFamily(file.Language);
            var calls = file.Structure.CallReferences ?? file.Structure.CallNames.Select(name => new FileCallReference(name));
            foreach (var call in calls)
            {
                var target = (languageFamily, call.ModuleSpecifier) switch
                {
                    (SupportedLanguage.Go, _) => goPackages.Resolve(file.Path, call),
                    (SupportedLanguage.Python, { } specifier) => ResolvePythonCall(file.Path, specifier, call.FallbackModuleSpecifier, pythonModules),
                    (_, { } specifier) => ResolveJavaScriptModule(file, specifier, modulePaths, moduleAliases),
                    _ => owners.GetValueOrDefault((languageFamily, call.Owner, call.Name), -1),
                };
                if (target >= 0 && target != file.Index
                                && !(call.IsValueArgument && nonCallableExports.GetValueOrDefault(target)?.Contains(call.Name) == true))
                {
                    var pair = (Math.Min(file.Index, target), Math.Max(file.Index, target));
                    scores[pair] = scores.GetValueOrDefault(pair) + 1;
                }
            }
        }

        return scores;
    }

    private static void AddUniqueOwner<TKey>(Dictionary<TKey, int> owners, TKey key, int index) where TKey : notnull
    {
        if (!owners.TryAdd(key, index) && owners[key] != index)
        {
            owners[key] = -1;
        }
    }

    private static void IndexModule(AnalyzedFile file, Dictionary<string, int> paths, Dictionary<string, int> aliases)
    {
        var path = NormalizeModulePath(file.Path);
        AddUniqueOwner(paths, path, file.Index);
        var stem = path[..^Path.GetExtension(path).Length];
        AddUniqueOwner(aliases, stem, file.Index);
        if (stem.EndsWith("/index", StringComparison.Ordinal))
        {
            AddUniqueOwner(aliases, stem[..^"/index".Length], file.Index);
        }
        else if (stem == "index")
        {
            AddUniqueOwner(aliases, string.Empty, file.Index);
        }
    }

    private static string NormalizeModulePath(string path) => path.Replace('\\', '/').TrimStart('/');

    private static int ResolveJavaScriptModule(
        AnalyzedFile source, string specifier, IReadOnlyDictionary<string, int> paths, IReadOnlyDictionary<string, int> aliases)
    {
        if (!specifier.StartsWith("./", StringComparison.Ordinal) && !specifier.StartsWith("../", StringComparison.Ordinal))
        {
            return -1;
        }

        var sourceSegments = NormalizeModulePath(source.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = sourceSegments.SkipLast(1).ToList();
        foreach (var segment in specifier.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return -1;
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(segment);
            }
        }

        var path = string.Join('/', segments);
        if (source.Language is SupportedLanguage.TypeScript or SupportedLanguage.Tsx)
        {
            if (path.EndsWith(".js", StringComparison.Ordinal)
                && (paths.TryGetValue(path[..^3] + ".ts", out var index)
                    || paths.TryGetValue(path[..^3] + ".tsx", out index)
                    || paths.TryGetValue(path[..^3] + ".d.ts", out index)))
            {
                return index;
            }

            if (path.EndsWith(".jsx", StringComparison.Ordinal)
                && (paths.TryGetValue(path[..^4] + ".tsx", out var jsxIndex) || paths.TryGetValue(path[..^4] + ".d.ts", out jsxIndex)))
            {
                return jsxIndex;
            }
        }

        return paths.TryGetValue(path, out var exactIndex) ? exactIndex : aliases.GetValueOrDefault(path, -1);
    }

    private static int ResolvePythonCall(string sourcePath, string specifier, string? fallbackSpecifier, IReadOnlyDictionary<string, int> paths)
    {
        var target = ResolvePythonModule(sourcePath, specifier, paths);
        return target < 0 && fallbackSpecifier is not null ? ResolvePythonModule(sourcePath, fallbackSpecifier, paths) : target;
    }

    private static int ResolvePythonModule(string sourcePath, string specifier, IReadOnlyDictionary<string, int> paths)
    {
        var module = specifier.TrimStart('.');
        var modulePath = module.Replace('.', '/');
        var relativeLevel = specifier.Length - module.Length;
        var source = NormalizeModulePath(sourcePath);
        if (relativeLevel > 0)
        {
            var sourceSegments = source.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (sourceSegments.Length <= relativeLevel)
            {
                return -1;
            }

            var package = string.Join('/', sourceSegments.Take(sourceSegments.Length - relativeLevel));
            modulePath = modulePath.Length == 0 ? package : package + "/" + modulePath;
        }

        if (TryFindPythonModule(paths, modulePath, out var index))
        {
            return index;
        }

        return relativeLevel == 0 && source.StartsWith("src/", StringComparison.Ordinal)
                                  && TryFindPythonModule(paths, "src/" + modulePath, out index)
            ? index
            : -1;
    }

    private static bool TryFindPythonModule(IReadOnlyDictionary<string, int> paths, string modulePath, out int index) =>
        paths.TryGetValue(modulePath + "/__init__.py", out index)
        || paths.TryGetValue(modulePath + ".py", out index)
        || paths.TryGetValue(modulePath + "/__init__.pyi", out index)
        || paths.TryGetValue(modulePath + ".pyi", out index);

    private static int FindGroup(int index, int[] parents)
    {
        while (index != parents[index])
        {
            parents[index] = parents[parents[index]];
            index = parents[index];
        }

        return index;
    }

    private static SupportedLanguage LanguageFamily(SupportedLanguage language) =>
        language is SupportedLanguage.TypeScript or SupportedLanguage.Tsx ? SupportedLanguage.JavaScript : language;

    private sealed record AnalyzedFile(int Index, string Path, SupportedLanguage Language, FileCallStructure Structure);
}
