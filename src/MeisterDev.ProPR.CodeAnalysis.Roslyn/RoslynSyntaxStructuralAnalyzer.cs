// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.Options;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.CodeAnalysis.Roslyn;

/// <summary>
///     Roslyn-syntax backend for <see cref="IStructuralCodeAnalyzer" />. Parses C#
///     per-file via <see cref="CSharpSyntaxTree.ParseText(string, CSharpParseOptions, string, Encoding, CancellationToken)" />.
/// </summary>
/// <remarks>
///     Invariants mirror the Tree-sitter backend: filesystem-free (caller supplies source), never
///     throws for input/parse problems (returns empty), bounded by <c>MaxStructuralParseBytes</c> and
///     <c>StructuralParseTimeoutMs</c>. <see cref="IsAvailable" /> is always true (managed).
/// </remarks>
public sealed class RoslynSyntaxStructuralAnalyzer : IStructuralCodeAnalyzer
{
    private readonly ILogger<RoslynSyntaxStructuralAnalyzer> _logger;
    private readonly IOptions<AiReviewOptions> _options;

    /// <summary>Creates the Roslyn-syntax analyzer.</summary>
    public RoslynSyntaxStructuralAnalyzer(
        IOptions<AiReviewOptions> options,
        ILogger<RoslynSyntaxStructuralAnalyzer> logger)
    {
        this._options = options;
        this._logger = logger;
    }

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    public bool CanAnalyze(string path)
    {
        return !string.IsNullOrEmpty(path)
               && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EnclosingDefinition>> ResolveEnclosingDefinitionsAsync(
        StructuralParseRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.SourceText) || request.ChangedLineRanges.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<EnclosingDefinition>>([]);
        }

        var root = this.TryParse(request.SourceText, request.Path, ct);
        if (root is null)
        {
            return Task.FromResult<IReadOnlyList<EnclosingDefinition>>([]);
        }

        try
        {
            var totalLines = root.GetText().Lines.Count;
            var declarations = CollectDeclarations(root);
            if (declarations.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<EnclosingDefinition>>([]);
            }

            var enclosing = new List<EnclosingDefinition>();
            var seen = new HashSet<(int, int, string?)>();

            foreach (var range in request.ChangedLineRanges)
            {
                if (range.IsEmpty)
                {
                    continue;
                }

                CollectEnclosingForRange(range, declarations, totalLines, seen, enclosing);
            }

            enclosing.Sort(static (a, b) =>
            {
                var byStart = a.StartLine.CompareTo(b.StartLine);
                return byStart != 0 ? byStart : a.EndLine.CompareTo(b.EndLine);
            });

            return Task.FromResult<IReadOnlyList<EnclosingDefinition>>(enclosing);
        }
        catch (Exception ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult<IReadOnlyList<EnclosingDefinition>>([]);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DefinitionSummary>> GetDefinitionsAsync(
        StructuralParseRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.SourceText))
        {
            return Task.FromResult<IReadOnlyList<DefinitionSummary>>([]);
        }

        var root = this.TryParse(request.SourceText, request.Path, ct);
        if (root is null)
        {
            return Task.FromResult<IReadOnlyList<DefinitionSummary>>([]);
        }

        try
        {
            var results = CollectDeclarations(root)
                .Select(d => new DefinitionSummary(d.Kind, d.Name, d.StartLine, d.EndLine))
                .OrderBy(static d => d.StartLine)
                .ThenBy(static d => d.EndLine)
                .ToList();

            return Task.FromResult<IReadOnlyList<DefinitionSummary>>(results);
        }
        catch (Exception ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult<IReadOnlyList<DefinitionSummary>>([]);
        }
    }

    /// <inheritdoc />
    public Task<FileCallStructure> GetFileCallStructureAsync(StructuralParseRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(request.SourceText))
        {
            return Task.FromResult(FileCallStructure.Empty);
        }

        using var analysisCts = this.CreateParseTimeout(ct);
        var analysisToken = analysisCts.Token;
        try
        {
            var root = this.ParseWithinSizeBound(request.SourceText, analysisToken);
            if (root is null)
            {
                return Task.FromResult(FileCallStructure.Empty);
            }

            var declarations = new HashSet<string>(StringComparer.Ordinal);
            var calls = new List<string>();
            var qualifiedCallables = new HashSet<QualifiedCallable>();
            var callReferences = new List<FileCallReference>();
            var bindings = CollectCallBindings(root, analysisToken);
            foreach (var node in root.DescendantNodes())
            {
                analysisToken.ThrowIfCancellationRequested();
                var (kind, name) = Classify(node);
                if (kind is DefinitionKind.Function or DefinitionKind.Method or DefinitionKind.Class && !string.IsNullOrEmpty(name))
                {
                    name = name.TrimStart('@');
                    declarations.Add(name);
                    var declaringType = node as TypeDeclarationSyntax ?? node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                    if (declaringType is not null && kind is DefinitionKind.Method or DefinitionKind.Class)
                    {
                        qualifiedCallables.Add(new QualifiedCallable(name, declaringType.Identifier.ValueText));
                        qualifiedCallables.Add(new QualifiedCallable(name, GetTypeName(declaringType, includeNamespace: false)));
                        qualifiedCallables.Add(new QualifiedCallable(name, GetTypeName(declaringType, includeNamespace: true)));
                    }

                    if (node is MethodDeclarationSyntax method
                        && method.ParameterList.Parameters.FirstOrDefault() is { } receiver
                        && receiver.Modifiers.Any(SyntaxKind.ThisKeyword)
                        && GetName(receiver.Type) is { } extendedType
                        && bindings.ResolveTypeAlias(extendedType, method) is { } extendedOwner)
                    {
                        qualifiedCallables.Add(new QualifiedCallable(method.Identifier.ValueText, extendedOwner));
                    }
                }

                var constructedType = node switch
                {
                    ObjectCreationExpressionSyntax construction => construction.Type,
                    ImplicitObjectCreationExpressionSyntax construction => GetTargetType(construction),
                    _ => null,
                };
                var target = node is InvocationExpressionSyntax invocationExpression
                    ? invocationExpression.Expression
                    : constructedType is NullableTypeSyntax nullable
                        ? nullable.ElementType
                        : constructedType;
                var identifier = target switch
                {
                    SimpleNameSyntax simple => simple.Identifier,
                    MemberAccessExpressionSyntax member => member.Name.Identifier,
                    MemberBindingExpressionSyntax binding => binding.Name.Identifier,
                    QualifiedNameSyntax qualified => qualified.Right.Identifier,
                    AliasQualifiedNameSyntax alias => alias.Name.Identifier,
                    _ => default,
                };
                if (identifier.RawKind != 0 && !identifier.IsMissing && identifier.Text != "nameof")
                {
                    calls.Add(identifier.ValueText);
                    if (GetName(constructedType) is { } typeName && bindings.ResolveTypeAlias(typeName, node) is { } owner)
                    {
                        callReferences.Add(new FileCallReference(owner[(owner.LastIndexOf('.') + 1)..], owner));
                    }
                    else if (node is InvocationExpressionSyntax invocation)
                    {
                        AddInvocationReference(callReferences, invocation, identifier.ValueText, bindings);
                    }
                }
            }

            analysisToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                new FileCallStructure(declarations, calls)
                {
                    QualifiedCallables = qualifiedCallables,
                    CallReferences = callReferences,
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (analysisToken.IsCancellationRequested)
        {
            return Task.FromResult(FileCallStructure.Empty);
        }
        catch (Exception ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult(FileCallStructure.Empty);
        }
    }

    private static TypeSyntax? GetTargetType(ImplicitObjectCreationExpressionSyntax construction)
    {
        ExpressionSyntax expression = construction;
        while (expression.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized;
        }

        return expression.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }
                when !declaration.Type.IsVar => declaration.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Type,
            CastExpressionSyntax cast => cast.Type,
            ArrowExpressionClauseSyntax arrow => GetDeclaredResultType(arrow.Parent),
            ReturnStatementSyntax statement => GetDeclaredResultType(
                statement.Ancestors().FirstOrDefault(node => node is MethodDeclarationSyntax or LocalFunctionStatementSyntax
                    or AnonymousFunctionExpressionSyntax or AccessorDeclarationSyntax)),
            _ => null,
        };
    }

    private static TypeSyntax? GetDeclaredResultType(SyntaxNode? declaration)
    {
        if (declaration is AccessorDeclarationSyntax accessor && accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
        {
            declaration = accessor.Parent?.Parent;
        }

        return declaration switch
        {
            MethodDeclarationSyntax method => GetMethodResultType(method.ReturnType, method.Modifiers),
            LocalFunctionStatementSyntax function => GetMethodResultType(function.ReturnType, function.Modifiers),
            PropertyDeclarationSyntax property => property.Type,
            IndexerDeclarationSyntax indexer => indexer.Type,
            _ => null,
        };
    }

    private static TypeSyntax? GetMethodResultType(TypeSyntax returnType, SyntaxTokenList modifiers)
    {
        if (!modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            return returnType;
        }

        var task = returnType switch
        {
            GenericNameSyntax generic => generic,
            QualifiedNameSyntax { Right: GenericNameSyntax generic } => generic,
            AliasQualifiedNameSyntax { Name: GenericNameSyntax generic } => generic,
            _ => null,
        };
        return task?.Identifier.ValueText is "Task" or "ValueTask"
               && task.TypeArgumentList.Arguments is [var result]
            ? result
            : null;
    }

    private static void AddInvocationReference(
        List<FileCallReference> calls,
        InvocationExpressionSyntax invocation,
        string name,
        CallBindings bindings)
    {
        if (invocation.Expression is SimpleNameSyntax simple)
        {
            if (simple is GenericNameSyntax || !bindings.TryGetValueBinding(invocation, name, out _))
            {
                calls.Add(new FileCallReference(name));
            }

            return;
        }

        var receiver = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Expression,
            MemberBindingExpressionSyntax => invocation.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
            _ => null,
        };
        var owner = ResolveReceiverType(receiver, invocation, name, bindings);
        if (!string.IsNullOrEmpty(owner) && bindings.ResolveTypeAlias(owner, invocation) is { } resolvedOwner)
        {
            calls.Add(new FileCallReference(name, resolvedOwner));
        }
    }

    private static string? ResolveReceiverType(
        ExpressionSyntax? receiver,
        InvocationExpressionSyntax invocation,
        string name,
        CallBindings bindings)
    {
        switch (receiver)
        {
            case BaseExpressionSyntax:
                return GetName(invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.BaseList?.Types.FirstOrDefault()?.Type);
            case ThisExpressionSyntax:
                return invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } type
                    ? ResolveThisOwner(type, name, bindings)
                    : null;
            case ObjectCreationExpressionSyntax creation:
                return GetName(creation.Type);
            case ImplicitObjectCreationExpressionSyntax creation:
                return GetName(GetTargetType(creation));
            case CastExpressionSyntax cast:
                return GetName(cast.Type);
            case ParenthesizedExpressionSyntax parenthesized:
                return ResolveReceiverType(parenthesized.Expression, invocation, name, bindings);
            case IdentifierNameSyntax identifier:
                return bindings.TryGetValueBinding(invocation, identifier.Identifier.ValueText, out var boundType) ? boundType : GetName(identifier);
            case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax member }:
                var enclosingType = invocation.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                return enclosingType is null
                    ? null
                    : bindings.ReceiverTypes.GetValueOrDefault(new ReceiverBindingKey(enclosingType, member.Identifier.ValueText, true));
            default:
                return GetName(receiver);
        }
    }

    private static string? ResolveThisOwner(TypeDeclarationSyntax type, string name, CallBindings bindings)
    {
        var key = new ReceiverBindingKey(type, name, true);
        if (bindings.ReceiverTypes.ContainsKey(key))
        {
            return null;
        }

        var isClass = type is ClassDeclarationSyntax
                      || type is RecordDeclarationSyntax record && !record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword);
        if (isClass && !type.Modifiers.Any(SyntaxKind.PartialKeyword) && !bindings.DeclaredMethods.Contains(key)
            && GetName(type.BaseList?.Types.FirstOrDefault()?.Type) is { } baseType)
        {
            return baseType;
        }

        return "global::" + GetTypeName(type, includeNamespace: true);
    }

    private static CallBindings CollectCallBindings(SyntaxNode root, CancellationToken ct)
    {
        var bindings = new CallBindings();
        foreach (var node in root.DescendantNodes())
        {
            ct.ThrowIfCancellationRequested();
            if (node is UsingDirectiveSyntax { Alias.Name.Identifier.ValueText: { } alias, Parent: { } aliasScope } directive
                && GetName(directive.Name) is { } target)
            {
                bindings.TypeAliases.TryAdd((aliasScope.SpanStart, aliasScope.RawKind, alias), target);
                continue;
            }

            if (node is MethodDeclarationSyntax { Parent: TypeDeclarationSyntax declaringType } method)
            {
                bindings.DeclaredMethods.Add(new ReceiverBindingKey(declaringType, method.Identifier.ValueText, true));
            }

            (SyntaxNode? scope, string? name, string? type, bool isMember) = node switch
            {
                ParameterSyntax parameter => (FindParameterScope(parameter), parameter.Identifier.ValueText, GetName(parameter.Type), false),
                PropertyDeclarationSyntax { Parent: TypeDeclarationSyntax owner } property =>
                    (owner, property.Identifier.ValueText, GetName(property.Type), true),
                VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax { Parent: TypeDeclarationSyntax owner } } declaration,
                } field => (owner, field.Identifier.ValueText, GetName(declaration.Type), true),
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable =>
                    (FindLocalScope(variable), variable.Identifier.ValueText, declaration.Type.IsVar
                        ? GetName((variable.Initializer?.Value as ObjectCreationExpressionSyntax)?.Type)
                        : GetName(declaration.Type), false),
                ForEachStatementSyntax loop => (loop, loop.Identifier.ValueText, GetName(loop.Type), false),
                CatchDeclarationSyntax { Parent: CatchClauseSyntax clause } declaration =>
                    (clause, declaration.Identifier.ValueText, GetName(declaration.Type), false),
                _ => (null, null, null, false),
            };
            if (scope is null || string.IsNullOrEmpty(name))
            {
                continue;
            }

            var key = new ReceiverBindingKey(scope, name, isMember);
            if (!bindings.ReceiverTypes.TryAdd(key, type) && bindings.ReceiverTypes[key] != type)
            {
                // Ambiguous bindings must not be interpreted as a static type reference.
                bindings.ReceiverTypes[key] = null;
            }
        }

        return bindings;
    }

    private static SyntaxNode? FindParameterScope(ParameterSyntax parameter)
    {
        var owner = parameter.Parent is BaseParameterListSyntax list ? list.Parent : parameter.Parent;
        return owner is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
            or IndexerDeclarationSyntax or TypeDeclarationSyntax
            ? owner
            : null;
    }

    private static SyntaxNode? FindLocalScope(SyntaxNode declaration) =>
        declaration.Ancestors().FirstOrDefault(node => node is BlockSyntax or SwitchSectionSyntax or ForStatementSyntax
            or UsingStatementSyntax or FixedStatementSyntax or CompilationUnitSyntax);

    private readonly record struct ReceiverBindingKey(int ScopeStart, int ScopeKind, string Identifier, bool IsMember)
    {
        public ReceiverBindingKey(SyntaxNode scope, string identifier, bool isMember)
            : this(scope.SpanStart, scope.RawKind, identifier, isMember)
        {
        }
    }

    private static string GetTypeName(TypeDeclarationSyntax type, bool includeNamespace)
    {
        return string.Join(
            '.',
            type.AncestorsAndSelf().Reverse().Select(node => node switch
            {
                TypeDeclarationSyntax declaration => declaration.Identifier.ValueText,
                BaseNamespaceDeclarationSyntax ns when includeNamespace => GetName(ns.Name),
                _ => null,
            }).OfType<string>());
    }

    private sealed class CallBindings
    {
        public Dictionary<ReceiverBindingKey, string?> ReceiverTypes { get; } = new();
        public HashSet<ReceiverBindingKey> DeclaredMethods { get; } = [];
        public Dictionary<(int Start, int Kind, string Alias), string> TypeAliases { get; } = new();

        public bool TryGetValueBinding(SyntaxNode context, string name, out string? type)
        {
            foreach (var scope in context.Ancestors())
            {
                if (this.ReceiverTypes.TryGetValue(new ReceiverBindingKey(scope, name, false), out type)
                    || this.ReceiverTypes.TryGetValue(new ReceiverBindingKey(scope, name, true), out type))
                {
                    return true;
                }
            }

            type = null;
            return false;
        }

        public string? ResolveTypeAlias(string name, SyntaxNode context)
        {
            const string globalQualifier = "global::";
            if (name.StartsWith(globalQualifier, StringComparison.Ordinal))
            {
                return name[globalQualifier.Length..];
            }

            var aliasSeparator = name.IndexOf("::", StringComparison.Ordinal);
            var separator = aliasSeparator >= 0 ? aliasSeparator : name.IndexOf('.');
            if (this.TypeAliases.Count == 0)
            {
                return aliasSeparator < 0 ? name : null;
            }

            var firstPart = separator < 0 ? name : name[..separator];
            foreach (var scope in context.Ancestors())
            {
                if (scope is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax
                    && this.TypeAliases.TryGetValue((scope.SpanStart, scope.RawKind, firstPart), out var target))
                {
                    if (target.StartsWith(globalQualifier, StringComparison.Ordinal))
                    {
                        target = target[globalQualifier.Length..];
                    }

                    if (target.Contains("::", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    return aliasSeparator >= 0
                        ? target + "." + name[(aliasSeparator + 2)..]
                        : separator < 0
                            ? target
                            : target + name[separator..];
                }
            }

            return aliasSeparator < 0 ? name : null;
        }
    }

    private static string? GetName(SyntaxNode? node)
    {
        return node switch
        {
            SimpleNameSyntax name => name.Identifier.ValueText,
            QualifiedNameSyntax qualified => JoinNames(GetName(qualified.Left), GetName(qualified.Right)),
            AliasQualifiedNameSyntax alias => alias.Alias.Identifier.ValueText + "::" + alias.Name.Identifier.ValueText,
            MemberAccessExpressionSyntax member => JoinNames(GetName(member.Expression), GetName(member.Name)),
            NullableTypeSyntax nullable => GetName(nullable.ElementType),
            _ => null,
        };
    }

    private static string? JoinNames(string? left, string? right) => left is not null && right is not null ? left + "." + right : null;

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> ConfirmReferenceLinesAsync(
        StructuralParseRequest request,
        string symbol,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.SourceText) || string.IsNullOrEmpty(symbol))
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }

        var root = this.TryParse(request.SourceText, request.Path, ct);
        if (root is null)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }

        try
        {
            var lines = new SortedSet<int>();

            // Identifier tokens are the real references. Tokens inside comments are trivia (not tokens),
            // and string/char/verbatim/interpolated text is a single literal token (not an IdentifierToken),
            // so iterating identifier tokens inherently excludes comment/string occurrences.
            // Identifier holes inside interpolated strings ARE IdentifierTokens and correctly count.
            foreach (var token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken)
                    && string.Equals(token.ValueText, symbol, StringComparison.Ordinal))
                {
                    lines.Add(token.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                }
            }

            return Task.FromResult<IReadOnlyList<int>>(lines.Count == 0 ? [] : lines.ToArray());
        }
        catch (Exception ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult<IReadOnlyList<int>>([]);
        }
    }

    /// <inheritdoc />
    public Task<string> ExtractCodeTextAsync(StructuralParseRequest request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.SourceText))
        {
            return Task.FromResult(string.Empty);
        }

        var root = this.TryParse(request.SourceText, request.Path, ct);
        if (root is null)
        {
            return Task.FromResult(string.Empty);
        }

        try
        {
            var chars = request.SourceText.ToCharArray();

            // Blank string/char/raw/utf8/interpolated-text literal tokens. Interpolation holes (`{x}`) are
            // separate tokens and stay as code. Newlines are preserved so line numbers are unchanged.
            var literalTokens = root.DescendantTokens().Where(token =>
                token.IsKind(SyntaxKind.StringLiteralToken)
                || token.IsKind(SyntaxKind.CharacterLiteralToken)
                || token.IsKind(SyntaxKind.InterpolatedStringTextToken)
                || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8StringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8SingleLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8MultiLineRawStringLiteralToken));
            foreach (var token in literalTokens)
            {
                BlankSpan(chars, token.Span);
            }

            // Comments are trivia, not tokens.
            var commentTrivia = root.DescendantTrivia().Where(trivia =>
                trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
                || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));
            foreach (var trivia in commentTrivia)
            {
                BlankSpan(chars, trivia.Span);
            }

            return Task.FromResult(new string(chars));
        }
        catch (ArgumentException ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult(string.Empty);
        }
        catch (InvalidOperationException ex)
        {
            this.LogFault(request.Path, ex);
            return Task.FromResult(string.Empty);
        }
    }

    private static void CollectEnclosingForRange(
        ChangedLineRange range,
        List<DeclarationInfo> declarations,
        int totalLines,
        HashSet<(int, int, string?)> seen,
        List<EnclosingDefinition> enclosing)
    {
        // 1-based inclusive overlap.
        var overlapping = declarations
            .Where(d => d.StartLine <= range.End && d.EndLine >= range.Start)
            .ToList();

        // Keep only the innermost: drop any declaration that strictly contains another overlapping one.
        foreach (var candidate in overlapping)
        {
            if (IsStrictlyOuterDeclaration(candidate, overlapping))
            {
                continue;
            }

            if (seen.Add((candidate.StartLine, candidate.EndLine, candidate.Name)))
            {
                enclosing.Add(new EnclosingDefinition(candidate.Kind, candidate.Name, candidate.StartLine, candidate.EndLine, totalLines));
            }
        }
    }

    private static bool IsStrictlyOuterDeclaration(DeclarationInfo candidate, List<DeclarationInfo> overlapping)
    {
        return overlapping.Any(other =>
            !ReferenceEquals(other.Node, candidate.Node)
            && other.StartLine >= candidate.StartLine
            && other.EndLine <= candidate.EndLine
            && (other.StartLine != candidate.StartLine || other.EndLine != candidate.EndLine));
    }

    private static void BlankSpan(char[] chars, TextSpan span)
    {
        var end = Math.Min(chars.Length, span.End);
        for (var i = Math.Max(0, span.Start); i < end; i++)
        {
            if (chars[i] != '\n')
            {
                chars[i] = ' ';
            }
        }
    }

    private SyntaxNode? TryParse(string source, string path, CancellationToken ct)
    {
        using var timeoutCts = this.CreateParseTimeout(ct);
        try
        {
            return this.ParseWithinSizeBound(source, timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancellation.
            return null;
        }
        catch (Exception ex)
        {
            // Malformed/truncated source never throws to the caller.
            this.LogFault(path, ex);
            return null;
        }
    }

    private CancellationTokenSource CreateParseTimeout(CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Max(1, this._options.Value.StructuralParseTimeoutMs));
        return timeout;
    }

    private SyntaxNode? ParseWithinSizeBound(string source, CancellationToken ct)
    {
        // The size limit matches the Tree-sitter parser bound.
        if (Encoding.UTF8.GetByteCount(source) > this._options.Value.MaxStructuralParseBytes)
        {
            return null;
        }

        return CSharpSyntaxTree.ParseText(source, cancellationToken: ct).GetRoot(ct);
    }

    private static List<DeclarationInfo> CollectDeclarations(SyntaxNode root)
    {
        var declarations = new List<DeclarationInfo>();

        foreach (var node in root.DescendantNodes())
        {
            var (kind, name) = Classify(node);
            if (kind is null)
            {
                continue;
            }

            var span = node.GetLocation().GetLineSpan();
            var startLine = span.StartLinePosition.Line + 1;
            var endLine = span.EndLinePosition.Line + 1;
            declarations.Add(new DeclarationInfo(node, kind.Value, name, startLine, endLine));
        }

        return declarations;
    }

    private static (DefinitionKind? Kind, string? Name) Classify(SyntaxNode node)
    {
        return node switch
        {
            ClassDeclarationSyntax c => (DefinitionKind.Class, c.Identifier.Text),
            RecordDeclarationSyntax r => (DefinitionKind.Class, r.Identifier.Text),
            StructDeclarationSyntax s => (DefinitionKind.Class, s.Identifier.Text),
            InterfaceDeclarationSyntax i => (DefinitionKind.Interface, i.Identifier.Text),
            EnumDeclarationSyntax e => (DefinitionKind.Enum, e.Identifier.Text),
            DelegateDeclarationSyntax d => (DefinitionKind.Other, d.Identifier.Text),
            MethodDeclarationSyntax m => (DefinitionKind.Method, m.Identifier.Text),
            ConstructorDeclarationSyntax ctor => (DefinitionKind.Method, ctor.Identifier.Text),
            DestructorDeclarationSyntax dtor => (DefinitionKind.Method, dtor.Identifier.Text),
            OperatorDeclarationSyntax op => (DefinitionKind.Method, op.OperatorToken.Text),
            LocalFunctionStatementSyntax lf => (DefinitionKind.Function, lf.Identifier.Text),
            PropertyDeclarationSyntax p => (DefinitionKind.Other, p.Identifier.Text),
            EventDeclarationSyntax ev => (DefinitionKind.Other, ev.Identifier.Text),
            IndexerDeclarationSyntax => (DefinitionKind.Other, "this[]"),
            EnumMemberDeclarationSyntax em => (DefinitionKind.Other, em.Identifier.Text),
            NamespaceDeclarationSyntax ns => (DefinitionKind.Module, ns.Name.ToString()),
            FileScopedNamespaceDeclarationSyntax fns => (DefinitionKind.Module, fns.Name.ToString()),
            _ => (null, null),
        };
    }

    private void LogFault(string path, Exception ex)
    {
        this._logger.LogWarning(
            ex,
            "Roslyn-syntax analysis fault for C# file {Path}. Returning empty (fail-soft).",
            path);
    }

    private sealed record DeclarationInfo(
        SyntaxNode Node,
        DefinitionKind Kind,
        string? Name,
        int StartLine,
        int EndLine);
}
