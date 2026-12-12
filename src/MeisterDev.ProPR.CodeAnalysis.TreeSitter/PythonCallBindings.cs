// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using TS = TreeSitter;

namespace MeisterDev.ProPR.CodeAnalysis.TreeSitter;

internal sealed class PythonCallBindings
{
    private readonly Dictionary<(TS.Node Scope, string Name), HashSet<ImportBinding>?> _bindings = new();
    private readonly HashSet<TS.Node> _wildcardScopes = [];

    public PythonCallBindings(TS.Node root, CancellationToken ct)
    {
        var nodes = new Stack<TS.Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            this.CollectBindings(node);
            foreach (var child in node.NamedChildren)
            {
                nodes.Push(child);
            }
        }
    }

    public FileCallReference? ResolveCall(TS.Node target, string name)
    {
        var expression = Unwrap(target);
        var qualified = expression.Type == "attribute";
        var qualifier = qualified ? GetQualifier(expression.GetChildForField("object")) : GetQualifier(expression);
        if (qualifier is null)
        {
            return null;
        }

        var localName = FirstPart(qualifier);
        foreach (var scope in EnclosingScopes(target))
        {
            if (!this._bindings.TryGetValue((scope, localName), out var imports))
            {
                if (!qualified && this._wildcardScopes.Contains(scope))
                {
                    // The parser cannot determine which names a wildcard import introduces.
                    return null;
                }

                continue;
            }

            var matches = imports?.Where(import => qualified
                    ? MatchesQualifier(import.Qualifier, qualifier)
                    : import.Qualifier == qualifier && import.ExportedName is not null)
                .OrderByDescending(import => import.Qualifier.Length)
                .Take(2).ToArray();
            if (matches is not [var match, ..]
                || (matches.Length > 1 && matches[1].Qualifier.Length == match.Qualifier.Length))
            {
                return null;
            }

            if (!qualified)
            {
                return new FileCallReference(match.ExportedName!, ModuleSpecifier: match.Module);
            }

            var module = match.ExportedName is { } member
                ? (match.Module.EndsWith('.') ? match.Module : match.Module + ".") + member
                : match.Module;
            var receiver = qualifier.Length > match.Qualifier.Length ? qualifier[(match.Qualifier.Length + 1)..] : null;
            return new FileCallReference(name, receiver, module)
            {
                FallbackModuleSpecifier = match.ExportedName is null ? null : match.Module,
            };
        }

        return qualified ? null : new FileCallReference(name);
    }

    private static bool MatchesQualifier(string prefix, string qualifier) =>
        qualifier == prefix || (qualifier.Length > prefix.Length && qualifier[prefix.Length] == '.' && qualifier.StartsWith(prefix, StringComparison.Ordinal));

    private void CollectBindings(TS.Node node)
    {
        switch (node.Type)
        {
            case "import_statement" or "import_from_statement":
                this.CollectImports(node);
                break;
            case "function_definition" or "class_definition":
                this.CollectLocals(EnclosingScopes(node).FirstOrDefault(), node.GetChildForField("name"));
                break;
            case "parameters" or "lambda_parameters":
                this.CollectLocals(node.Parent, node);
                break;
            case "assignment" or "augmented_assignment" or "for_statement" or "for_in_clause":
                this.CollectLocals(EnclosingScopes(node).FirstOrDefault(), node.GetChildForField("left"));
                break;
            case "named_expression":
                this.CollectLocals(EnclosingScopes(node).FirstOrDefault(), node.GetChildForField("name"));
                break;
            case "as_pattern" when node.Parent?.Type is "with_item" or "except_clause":
                this.CollectLocals(EnclosingScopes(node).FirstOrDefault(), node.GetChildForField("alias"));
                break;
        }
    }

    private void CollectImports(TS.Node statement)
    {
        var scope = EnclosingScopes(statement).FirstOrDefault();
        if (scope is null)
        {
            return;
        }

        var source = statement.GetChildForField("module_name")?.Text;
        var children = statement.NamedChildren;
        if (source is not null && children.Any(child => child.Type == "wildcard_import"))
        {
            this._wildcardScopes.Add(scope);
            return;
        }

        for (var index = 0; index < children.Count; index++)
        {
            if (statement.GetFieldNameForNamedChild(index) != "name")
            {
                continue;
            }

            var item = children[index];
            var name = (item.Type == "aliased_import" ? item.GetChildForField("name") : item)?.Text;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var alias = item.GetChildForField("alias")?.Text;
            var qualifier = alias ?? name;
            var key = (scope, FirstPart(qualifier));
            if (!this._bindings.TryGetValue(key, out var bindings))
            {
                bindings = [];
                this._bindings.Add(key, bindings);
            }

            // A local assignment makes the import binding uncertain for grouping.
            bindings?.Add(source is null ? new ImportBinding(name, qualifier, null) : new ImportBinding(source, qualifier, name));
        }
    }

    private void CollectLocals(TS.Node? scope, TS.Node? binding)
    {
        if (scope is null || binding is null)
        {
            return;
        }

        var nodes = new Stack<TS.Node>();
        nodes.Push(binding);
        while (nodes.TryPop(out var node))
        {
            switch (node.Type)
            {
                case "identifier":
                    this._bindings[(scope, node.Text)] = null;
                    break;
                case "default_parameter" or "typed_default_parameter":
                    if (node.GetChildForField("name") is { } parameter)
                    {
                        nodes.Push(parameter);
                    }

                    break;
                case "typed_parameter":
                    if (node.FirstNamedChild is { } first)
                    {
                        nodes.Push(first);
                    }

                    break;
                case "parameters" or "lambda_parameters" or "tuple_pattern" or "list_pattern" or "pattern_list"
                    or "list_splat_pattern" or "dictionary_splat_pattern" or "as_pattern_target":
                    foreach (var child in node.NamedChildren)
                    {
                        nodes.Push(child);
                    }

                    break;
            }
        }
    }

    private static IEnumerable<TS.Node> EnclosingScopes(TS.Node node)
    {
        var skipClassBindings = false;
        var inIterable = false;
        for (var scope = node.Parent; scope is not null; node = scope, scope = scope.Parent)
        {
            switch (scope.Type)
            {
                case "function_definition" or "lambda" when scope.GetChildForField("body") == node:
                    yield return scope;
                    skipClassBindings = true;
                    break;
                case "for_in_clause":
                    inIterable = scope.GetChildForField("right") == node;
                    break;
                case "list_comprehension" or "dictionary_comprehension" or "set_comprehension" or "generator_expression":
                    // The first iterable is evaluated in the enclosing scope. The body does not capture class bindings.
                    if (!inIterable || scope.NamedChildren.FirstOrDefault(child => child.Type == "for_in_clause") != node)
                    {
                        yield return scope;
                        skipClassBindings = true;
                    }

                    inIterable = false;
                    break;
                case "class_definition" when !skipClassBindings && scope.GetChildForField("body") == node:
                case "module":
                    yield return scope;
                    break;
            }
        }
    }

    private static TS.Node Unwrap(TS.Node node)
    {
        while (node.Type == "parenthesized_expression"
               && node.NamedChildren.FirstOrDefault(child => child.Type != "comment") is { } inner)
        {
            node = inner;
        }

        return node;
    }

    private static string? GetQualifier(TS.Node? node)
    {
        if (node is { Type: "identifier" })
        {
            return node.Text;
        }

        var parts = new Stack<string>();
        while (node is not null)
        {
            node = Unwrap(node);
            if (node.Type == "identifier")
            {
                parts.Push(node.Text);
                return string.Join('.', parts);
            }

            if (node.Type != "attribute" || node.GetChildForField("attribute") is not { Type: "identifier" } attribute)
            {
                return null;
            }

            parts.Push(attribute.Text);
            node = node.GetChildForField("object");
        }

        return null;
    }

    private static string FirstPart(string qualifier)
    {
        var separator = qualifier.IndexOf('.');
        return separator >= 0 ? qualifier[..separator] : qualifier;
    }

    private sealed record ImportBinding(string Module, string Qualifier, string? ExportedName);
}
