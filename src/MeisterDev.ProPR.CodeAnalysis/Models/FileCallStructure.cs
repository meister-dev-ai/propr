// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.CodeAnalysis;

/// <summary>Callable declarations and syntactic call target names in one source file.</summary>
/// <param name="CallableNames">Names declared in the file, including constructible types.</param>
/// <param name="CallNames">The target name of each call in source order. Repeated calls are retained.</param>
public sealed record FileCallStructure(IReadOnlyCollection<string> CallableNames, IReadOnlyList<string> CallNames)
{
    /// <summary>Callable names with a declaring type, when the parser can identify it.</summary>
    public IReadOnlyCollection<QualifiedCallable> QualifiedCallables { get; init; } = [];

    /// <summary>
    ///     Call references used for coupling. A parser may omit calls whose qualified receiver cannot be
    ///     resolved. A null value retains name-based matching for analyzers that only provide call names.
    /// </summary>
    public IReadOnlyList<FileCallReference>? CallReferences { get; init; }

    /// <summary>Exported bindings that the parser can identify as non-callable values.</summary>
    public IReadOnlyCollection<string> NonCallableExports { get; init; } = [];

    /// <summary>No declarations or calls could be extracted.</summary>
    public static FileCallStructure Empty { get; } = new([], []);
}

/// <summary>A callable name scoped to its declaring type.</summary>
public sealed record QualifiedCallable(string Name, string Owner);

/// <summary>A call or callable reference with any owner or module evident in the syntax.</summary>
public sealed record FileCallReference(string Name, string? Owner = null, string? ModuleSpecifier = null, bool IsValueArgument = false)
{
    /// <summary>The source module to check when an imported member does not resolve as a submodule.</summary>
    public string? FallbackModuleSpecifier { get; init; }
}
