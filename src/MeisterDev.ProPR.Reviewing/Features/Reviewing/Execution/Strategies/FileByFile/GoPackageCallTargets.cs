// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.CodeAnalysis;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

internal sealed class GoPackageCallTargets
{
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Directory, string? Package, string Name), int> _localFunctions = new();
    private readonly Dictionary<(string Directory, string? Package, string Name), int> _importableFunctions = new();

    public void Add(string path, IReadOnlyCollection<QualifiedCallable> functions, int index)
    {
        var directory = GetDirectory(path);
        this._directories.Add(directory);
        var testFile = path.EndsWith("_test.go", StringComparison.Ordinal);
        foreach (var function in functions)
        {
            Register(this._localFunctions, (directory, function.Owner, function.Name), index);
            if (!testFile && function.Name.Length > 0 && char.IsUpper(function.Name, 0))
            {
                Register(this._importableFunctions, (directory, function.Owner, function.Name), index);
                Register(this._importableFunctions, (directory, null, function.Name), index);
            }
        }
    }

    public int Resolve(string sourcePath, FileCallReference call)
    {
        var sourceDirectory = GetDirectory(sourcePath);
        if (call.ModuleSpecifier is not { } specifier)
        {
            return this._localFunctions.GetValueOrDefault((sourceDirectory, call.Owner, call.Name), -1);
        }

        var directory = this.FindImportedDirectory(sourceDirectory, specifier);
        return directory is null ? -1 : this._importableFunctions.GetValueOrDefault((directory, call.Owner, call.Name), -1);
    }

    private string? FindImportedDirectory(string sourceDirectory, string specifier)
    {
        if (specifier.StartsWith("./", StringComparison.Ordinal) || specifier.StartsWith("../", StringComparison.Ordinal))
        {
            var segments = sourceDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            foreach (var segment in specifier.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    if (segments.Count == 0)
                    {
                        return null;
                    }

                    segments.RemoveAt(segments.Count - 1);
                }
                else if (segment != ".")
                {
                    segments.Add(segment);
                }
            }

            return string.Join('/', segments);
        }

        // The module prefix is unavailable for most reviews. Require a matching directory with multiple
        // components so an external import cannot match by package basename alone.
        for (var start = 0; start < specifier.Length;)
        {
            var slash = specifier.IndexOf('/', start);
            if (slash < 0)
            {
                break;
            }

            var suffix = specifier[start..];
            if (this._directories.Contains(suffix))
            {
                return suffix;
            }

            start = slash + 1;
        }

        return null;
    }

    private static string GetDirectory(string path)
    {
        var canonical = path.Replace('\\', '/').TrimStart('/');
        return canonical[..Math.Max(0, canonical.LastIndexOf('/'))];
    }

    private static void Register(
        Dictionary<(string Directory, string? Package, string Name), int> functions,
        (string Directory, string? Package, string Name) key,
        int index)
    {
        if (!functions.TryAdd(key, index) && functions[key] != index)
        {
            functions[key] = -1;
        }
    }
}
