// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using TS = TreeSitter;

namespace MeisterDev.ProPR.CodeAnalysis.TreeSitter;

internal sealed class GoCallBindings
{
    private readonly Dictionary<string, ImportBinding?> _imports = new(StringComparer.Ordinal);
    private readonly Dictionary<(TS.Node Scope, string Name), TS.Node> _locals = new();
    private readonly string? _package;

    public GoCallBindings(TS.Node root, CancellationToken ct)
    {
        this._package = root.NamedChildren.FirstOrDefault(node => node.Type == "package_clause")
            ?.NamedChildren.FirstOrDefault(node => node.Type == "package_identifier")?.Text;
        this.Declarations = this._package is null
            ? []
            : root.NamedChildren
                .Where(node => node.Type == "function_declaration")
                .Select(node => node.GetChildForField("name")?.Text)
                .OfType<string>()
                .Select(name => new QualifiedCallable(name, this._package))
                .ToArray();

        var nodes = new Stack<TS.Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            if (node.Type == "import_spec")
            {
                this.CollectImport(node);
            }
            else
            {
                this.CollectLocal(node);
            }

            foreach (var child in node.NamedChildren)
            {
                nodes.Push(child);
            }
        }
    }

    public IReadOnlyCollection<QualifiedCallable> Declarations { get; }

    public FileCallReference? ResolveCall(TS.Node target, string name)
    {
        while (target.Type is "parenthesized_expression" or "index_expression"
               && target.FirstNamedChild is { } inner)
        {
            target = inner;
        }

        if (target.Type == "identifier")
        {
            return this._package is not null && !this.IsLocallyBound(target, name)
                ? new FileCallReference(name, this._package)
                : null;
        }

        if (target.Type != "selector_expression"
            || target.GetChildForField("operand") is not { Type: "identifier" } receiver
            || this.IsLocallyBound(target, receiver.Text)
            || this._imports.GetValueOrDefault(receiver.Text) is not { } import)
        {
            return null;
        }

        return new FileCallReference(name, import.ExpectedPackage, import.Path);
    }

    private void CollectImport(TS.Node node)
    {
        var literal = node.GetChildForField("path")?.Text;
        if (literal is null || literal.Length < 3)
        {
            return;
        }

        var path = literal[1..^1];
        var package = path[(path.LastIndexOf('/') + 1)..];
        var alias = node.GetChildForField("name")?.Text;
        if (package.Length == 0 || alias is "." or "_" || path.AsSpan().ContainsAny('\\', '\r', '\n'))
        {
            return;
        }

        var binding = new ImportBinding(path, alias is null ? package : null);
        if (!this._imports.TryAdd(alias ?? package, binding))
        {
            this._imports[alias ?? package] = null;
        }
    }

    private void CollectLocal(TS.Node node)
    {
        IEnumerable<TS.Node>? identifiers = node.Type switch
        {
            "parameter_declaration" or "variadic_parameter_declaration" or "var_spec"
                or "const_spec" or "type_spec" or "type_alias" => node.GetChildrenForField("name"),
            "short_var_declaration" => node.GetChildForField("left")?.NamedChildren,
            "range_clause" when node.Children.Any(child => child.Type == ":=") => node.GetChildForField("left")?.NamedChildren,
            _ => null,
        };
        if (identifiers is null || FindScope(node) is not { } scope)
        {
            return;
        }

        foreach (var identifier in identifiers.Where(child => child.Type is "identifier" or "type_identifier"))
        {
            var key = (scope, identifier.Text);
            if (!this._locals.TryGetValue(key, out var previous) || node.EndIndex < previous.EndIndex)
            {
                this._locals[key] = node;
            }
        }
    }

    private static TS.Node? FindScope(TS.Node node)
    {
        for (var scope = node.Parent; scope is not null; scope = scope.Parent)
        {
            if (scope.Type is "block" or "function_declaration" or "method_declaration" or "func_literal"
                or "for_statement" or "if_statement" or "expression_switch_statement" or "type_switch_statement"
                or "expression_case" or "type_case" or "communication_case")
            {
                return scope;
            }
        }

        return null;
    }

    private bool IsLocallyBound(TS.Node node, string name)
    {
        for (var scope = node.Parent; scope is not null; scope = scope.Parent)
        {
            if (this._locals.TryGetValue((scope, name), out var declaration) && declaration.EndIndex <= node.StartIndex)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record ImportBinding(string Path, string? ExpectedPackage);
}
