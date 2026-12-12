// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using TS = TreeSitter;

namespace MeisterDev.ProPR.CodeAnalysis.TreeSitter;

internal sealed class JavaCallBindings
{
    private readonly Dictionary<string, string?> _imports = new(StringComparer.Ordinal);
    private readonly Dictionary<(TS.Node Scope, string Name), TS.Node> _locals = new();
    private readonly HashSet<(TS.Node Scope, string Name)> _fields = [];
    private readonly HashSet<QualifiedCallable> _staticMethods = [];
    private readonly string _scopePrefix;

    public JavaCallBindings(TS.Node root, string path, CancellationToken ct)
    {
        var packageDeclaration = root.NamedChildren.FirstOrDefault(node => node.Type == "package_declaration");
        var package = ReadName(packageDeclaration?.NamedChildren.FirstOrDefault(node => node.Type is "scoped_identifier" or "identifier"));
        var canonicalPath = path.Replace('\\', '/').TrimStart('/');
        var lastSeparator = canonicalPath.LastIndexOf('/');
        this._scopePrefix = package is null ? canonicalPath[..Math.Max(0, lastSeparator)] + ":" : package + ".";

        var nodes = new Stack<TS.Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            if (node.Type == "import_declaration")
            {
                this.CollectImport(node);
            }
            else if (node.Type == "method_declaration"
                     && node.NamedChildren.FirstOrDefault(child => child.Type == "modifiers")
                         ?.Children.Any(child => child.Type == "static") == true
                     && node.GetChildForField("name") is { } method
                     && this.GetDeclaringType(node) is { } owner)
            {
                this._staticMethods.Add(new QualifiedCallable(method.Text, owner));
            }
            else
            {
                this.CollectValues(node);
            }

            foreach (var child in node.NamedChildren)
            {
                nodes.Push(child);
            }
        }
    }

    public IReadOnlyCollection<QualifiedCallable> StaticMethods => this._staticMethods;

    public FileCallReference? ResolveQualifiedMethod(TS.Node receiver, string name)
    {
        if (ReadName(receiver) is not { } qualifier)
        {
            return null;
        }

        var dot = qualifier.IndexOf('.');
        var firstPart = dot < 0 ? qualifier : qualifier[..dot];
        if (this.IsLocallyBound(receiver, firstPart))
        {
            return null;
        }

        if (this._imports.TryGetValue(firstPart, out var imported))
        {
            return imported is null
                ? null
                : new FileCallReference(name, dot < 0 ? imported : imported + qualifier[dot..]);
        }

        var className = qualifier.AsSpan()[(qualifier.LastIndexOf('.') + 1)..];
        if (className.IsEmpty || !char.IsUpper(className[0]))
        {
            return null;
        }

        // A lower-case leading component in a qualified class reference names a package.
        var owner = dot >= 0 && char.IsLower(firstPart[0]) ? qualifier : this._scopePrefix + qualifier;
        return new FileCallReference(name, owner);
    }

    private void CollectImport(TS.Node node)
    {
        if (node.Children.Any(child => child.Type is "static" or "asterisk" or "*")
            || ReadName(node.NamedChildren.FirstOrDefault(child => child.Type is "scoped_identifier" or "identifier")) is not { } imported)
        {
            return;
        }

        var shortName = imported[(imported.LastIndexOf('.') + 1)..];
        if (!this._imports.TryAdd(shortName, imported) && this._imports[shortName] != imported)
        {
            this._imports[shortName] = null;
        }
    }

    private string? GetDeclaringType(TS.Node node)
    {
        var names = new Stack<string>();
        for (var scope = node.Parent; scope is not null; scope = scope.Parent)
        {
            if (IsType(scope) && scope.GetChildForField("name") is { } type)
            {
                names.Push(type.Text);
            }
            else if (scope.Type is "method_declaration" or "constructor_declaration" or "lambda_expression")
            {
                return null;
            }
        }

        return names.Count == 0 ? null : this._scopePrefix + string.Join('.', names);
    }

    private void CollectValues(TS.Node node)
    {
        if (node.Type == "lambda_expression" && node.GetChildForField("parameters") is { } parameters)
        {
            if (parameters.Type == "identifier")
            {
                this._locals[(node, parameters.Text)] = parameters;
            }
            else if (parameters.Type == "inferred_parameters")
            {
                foreach (var parameter in parameters.NamedChildren.Where(child => child.Type == "identifier"))
                {
                    this._locals[(node, parameter.Text)] = parameter;
                }
            }

            return;
        }

        if (node.Type is not ("variable_declarator" or "formal_parameter" or "catch_formal_parameter"
                or "enhanced_for_statement" or "resource")
            || node.GetChildForField("name") is not { } name)
        {
            return;
        }

        var field = node.Parent?.Type is "field_declaration" or "constant_declaration";
        for (var scope = node.Type == "enhanced_for_statement" ? node : node.Parent;
             scope is not null;
             scope = scope.Parent)
        {
            if (field && IsType(scope))
            {
                this._fields.Add((scope, name.Text));
                return;
            }

            if (!field && scope.Type is "block" or "for_statement" or "enhanced_for_statement" or "lambda_expression"
                    or "method_declaration" or "constructor_declaration" or "catch_clause" or "try_with_resources_statement")
            {
                if (!this._locals.TryGetValue((scope, name.Text), out var previous) || name.StartIndex < previous.StartIndex)
                {
                    this._locals[(scope, name.Text)] = name;
                }

                return;
            }
        }
    }

    private bool IsLocallyBound(TS.Node node, string name)
    {
        for (var scope = node.Parent; scope is not null; scope = scope.Parent)
        {
            if (this._fields.Contains((scope, name))
                || (this._locals.TryGetValue((scope, name), out var declaration) && declaration.StartIndex < node.StartIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsType(TS.Node node) =>
        node.Type is "class_declaration" or "interface_declaration" or "enum_declaration" or "record_declaration";

    private static string? ReadName(TS.Node? node)
    {
        var parts = new Stack<string>();
        while (node?.Type is "field_access" or "scoped_identifier")
        {
            var fieldAccess = node.Type == "field_access";
            if (node.GetChildForField(fieldAccess ? "field" : "name") is not { Type: "identifier" } part)
            {
                return null;
            }

            parts.Push(part.Text);
            node = node.GetChildForField(fieldAccess ? "object" : "scope");
        }

        if (node?.Type != "identifier")
        {
            return null;
        }

        parts.Push(node.Text);
        return string.Join('.', parts);
    }
}
