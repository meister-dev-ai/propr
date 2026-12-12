// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using TS = TreeSitter;

namespace MeisterDev.ProPR.CodeAnalysis.TreeSitter;

internal sealed class JavaScriptCallBindings
{
    private readonly Dictionary<string, ImportBinding> _imports;
    private readonly Dictionary<TS.Node, HashSet<string>> _shadows = new();

    public JavaScriptCallBindings(TS.Node root, CancellationToken ct)
    {
        this._imports = CollectImports(root);
        if (this._imports.Count > 0)
        {
            this.CollectShadows(root, ct);
        }

        this.NonCallableExports = CollectNonCallableExports(root);
    }

    public IReadOnlyCollection<string> NonCallableExports { get; }

    public bool IsImportName(string name) => this._imports.ContainsKey(name);

    public FileCallReference? GetImportReference(TS.Node target, bool isValueArgument = false)
    {
        target = UnwrapValue(target);
        var isMember = target.Type is "member_expression" or "subscript_expression";
        var propertyName = target.Type switch
        {
            "member_expression" => target.GetChildForField("property")?.Text,
            "subscript_expression" => ReadStaticPropertyName(target.GetChildForField("index")),
            _ => null,
        };
        if (isMember && propertyName is null)
        {
            return null;
        }

        var binding = isMember && target.GetChildForField("object") is { } receiver
            ? UnwrapValue(receiver)
            : target;
        if (binding is not { Type: "identifier" or "type_identifier" }
            || !this._imports.TryGetValue(binding.Text, out var import)
            || Ancestors(binding.Parent).Any(scope => this._shadows.TryGetValue(scope, out var names) && names.Contains(binding.Text)))
        {
            return null;
        }

        var exportName = import.ExportName;
        if (isMember && import.IsNamespace)
        {
            exportName = propertyName!;
        }
        else if (isMember)
        {
            // A property of an imported object is a different value from its exported binding.
            isValueArgument = false;
        }
        else if (isValueArgument && import.IsNamespace)
        {
            return null;
        }

        return new FileCallReference(exportName, ModuleSpecifier: import.Module, IsValueArgument: isValueArgument);
    }

    public void AddImportedReferences(List<FileCallReference> references, TS.Node node)
    {
        if (node.Type is "jsx_opening_element" or "jsx_self_closing_element"
            && node.GetChildForField("name") is { } component
            && !IsIntrinsicJsxTag(component)
            && this.GetImportReference(component) is { } componentReference)
        {
            references.Add(componentReference);
        }

        if (node.Type == "jsx_attribute"
            && node.NamedChildren.FirstOrDefault(child => child.Type == "jsx_expression") is { } attribute
            && FirstExpressionChild(attribute) is { } value
            && this.GetImportReference(value, isValueArgument: true) is { } attributeReference)
        {
            references.Add(attributeReference);
        }

        if (node.Type is not ("call_expression" or "new_expression") || node.GetChildForField("arguments") is not { } arguments)
        {
            return;
        }

        foreach (var argument in arguments.NamedChildren)
        {
            if (this.GetImportReference(argument, isValueArgument: true) is { } reference)
            {
                references.Add(reference);
            }
        }
    }

    private static bool IsIntrinsicJsxTag(TS.Node tag) =>
        tag.Type == "identifier" && tag.Text is { Length: > 0 } name
                                 && (name[0] is >= 'a' and <= 'z' || name.Contains('-'));

    private static string? ReadStaticPropertyName(TS.Node? index)
    {
        if (index?.Type is not ("string" or "template_string") || index.NamedChildren.Any(child => child.Type != "string_fragment"))
        {
            return null;
        }

        var text = index.Text;
        return text.Length >= 2 && text[0] == text[^1] ? text[1..^1] : null;
    }

    private static Dictionary<string, ImportBinding> CollectImports(TS.Node root)
    {
        var imports = new Dictionary<string, ImportBinding>(StringComparer.Ordinal);
        foreach (var statement in root.NamedChildren.Where(node => node.Type == "import_statement"))
        {
            var source = statement.GetChildForField("source")?.Text;
            var clause = statement.NamedChildren.FirstOrDefault(child => child.Type == "import_clause");
            if (source is not { Length: > 2 } || clause is null)
            {
                continue;
            }

            var module = source[1..^1];
            foreach (var child in clause.NamedChildren)
            {
                if (child.Type == "identifier")
                {
                    imports[child.Text] = new ImportBinding(module, "default");
                }
                else if (child.Type == "namespace_import" && child.LastNamedChild is { Type: "identifier" } alias)
                {
                    imports[alias.Text] = new ImportBinding(module, "*", IsNamespace: true);
                }
                else if (child.Type == "named_imports")
                {
                    foreach (var specifier in child.NamedChildren.Where(node => node.Type == "import_specifier"))
                    {
                        if (specifier.GetChildForField("name") is { } export)
                        {
                            imports[specifier.GetChildForField("alias")?.Text ?? export.Text] = new ImportBinding(module, export.Text);
                        }
                    }
                }
            }
        }

        return imports;
    }

    private void CollectShadows(TS.Node root, CancellationToken ct)
    {
        var nodes = new Stack<TS.Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            if (IsFunctionScope(node))
            {
                this.AddShadowBindings(node, node.GetChildForField("parameters") ?? node.GetChildForField("parameter"));
            }

            switch (node.Type)
            {
                case "variable_declarator":
                    this.AddShadowBindings(FindScope(node.Parent, functionScoped: node.Parent?.Type == "variable_declaration"), node.GetChildForField("name"));
                    break;
                case "for_in_statement" when node.GetChildForField("kind") is { } declarationKind:
                    this.AddShadowBindings(
                        declarationKind.Type == "var" ? FindScope(node.Parent, functionScoped: true) : node,
                        node.GetChildForField("left"));
                    break;
                case "function_declaration" or "generator_function_declaration" or "class_declaration":
                    this.AddShadowBindings(FindScope(node.Parent, functionScoped: false), node.GetChildForField("name"));
                    break;
                case "function_expression" or "generator_function" or "class" or "catch_clause":
                    this.AddShadowBindings(node, node.GetChildForField("name") ?? node.GetChildForField("parameter"));
                    break;
            }

            foreach (var child in node.NamedChildren)
            {
                nodes.Push(child);
            }
        }
    }

    private void AddShadowBindings(TS.Node? scope, TS.Node? binding)
    {
        if (scope is null || binding is null)
        {
            return;
        }

        var pending = new Stack<TS.Node>();
        pending.Push(binding);
        while (pending.TryPop(out var node))
        {
            switch (node.Type)
            {
                case "identifier" or "type_identifier" or "shorthand_property_identifier_pattern":
                    if (this._imports.ContainsKey(node.Text))
                    {
                        if (!this._shadows.TryGetValue(scope, out var names))
                        {
                            names = new HashSet<string>(StringComparer.Ordinal);
                            this._shadows.Add(scope, names);
                        }

                        names.Add(node.Text);
                    }

                    break;
                case "formal_parameters" or "object_pattern" or "array_pattern" or "rest_pattern":
                    foreach (var child in node.NamedChildren)
                    {
                        pending.Push(child);
                    }

                    break;
                case "required_parameter" or "optional_parameter":
                    PushField("pattern");
                    break;
                case "assignment_pattern" or "object_assignment_pattern":
                    PushField("left");
                    break;
                case "pair_pattern":
                    PushField("value");
                    break;
            }

            void PushField(string field)
            {
                if (node.GetChildForField(field) is { } child)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static TS.Node? FindScope(TS.Node? node, bool functionScoped)
    {
        var scope = Ancestors(node).FirstOrDefault(candidate => candidate.Type == "program"
                                                                || (functionScoped
                                                                    ? IsFunctionScope(candidate)
                                                                    : candidate.Type is "statement_block" or "switch_body" or "for_statement"
                                                                        or "for_in_statement"));
        // Parameter initializers run outside the environment for function-body variables.
        return functionScoped && scope is not null && IsFunctionScope(scope) ? scope.GetChildForField("body") : scope;
    }

    private static IEnumerable<TS.Node> Ancestors(TS.Node? node)
    {
        for (var scope = node; scope is not null; scope = scope.Parent)
        {
            yield return scope;
        }
    }

    private static bool IsFunctionScope(TS.Node node) =>
        node.Type is "function_declaration" or "function_expression" or "generator_function_declaration"
            or "generator_function" or "method_definition" or "arrow_function";

    private static HashSet<string> CollectNonCallableExports(TS.Node root)
    {
        var localConstants = root.NamedChildren
            .SelectMany(statement => GetLiteralConstNames(statement.Type == "export_statement" ? statement.GetChildForField("declaration") : statement))
            .ToHashSet(StringComparer.Ordinal);
        var exports = new HashSet<string>(StringComparer.Ordinal);
        foreach (var statement in root.NamedChildren.Where(node => node.Type == "export_statement"))
        {
            if (statement.GetChildForField("source") is not null)
            {
                continue;
            }

            exports.UnionWith(GetLiteralConstNames(statement.GetChildForField("declaration")));
            if (statement.NamedChildren.FirstOrDefault(child => child.Type == "export_clause") is { } exportClause)
            {
                foreach (var specifier in exportClause.NamedChildren.Where(child => child.Type == "export_specifier"))
                {
                    if (specifier.GetChildForField("name") is { Type: "identifier" } name && localConstants.Contains(name.Text))
                    {
                        exports.Add(specifier.GetChildForField("alias")?.Text ?? name.Text);
                    }
                }
            }

            var value = statement.GetChildForField("value");
            if (IsLiteralValue(value) || (value is { Type: "identifier" } && localConstants.Contains(value.Text)))
            {
                exports.Add("default");
            }
        }

        return exports;
    }

    private static IEnumerable<string> GetLiteralConstNames(TS.Node? declaration)
    {
        if (declaration?.GetChildForField("kind") is not { Type: "const" })
        {
            yield break;
        }

        foreach (var variable in declaration.NamedChildren.Where(node => node.Type == "variable_declarator"))
        {
            if (variable.GetChildForField("name") is { Type: "identifier" } name && IsLiteralValue(variable.GetChildForField("value")))
            {
                yield return name.Text;
            }
        }
    }

    private static TS.Node UnwrapValue(TS.Node target)
    {
        while (target.Type is "parenthesized_expression" or "as_expression" or "satisfies_expression" or "non_null_expression"
               && FirstExpressionChild(target) is { } expression)
        {
            target = expression;
        }

        return target;
    }

    private static TS.Node? FirstExpressionChild(TS.Node node) => node.NamedChildren.FirstOrDefault(child => child.Type != "comment");

    private static bool IsLiteralValue(TS.Node? node) =>
        node?.Type switch
        {
            "number" or "string" or "template_string" or "true" or "false" or "null" or "regex" or "array" or "object" => true,
            "as_expression" or "satisfies_expression" or "parenthesized_expression" => IsLiteralValue(node.FirstNamedChild),
            _ => false,
        };

    private sealed record ImportBinding(string Module, string ExportName, bool IsNamespace = false);
}
