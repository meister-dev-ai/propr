// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using MeisterDev.ProPR.Hosting;
using Xunit;

namespace MeisterDev.ProPR.Api.Tests.Architecture;

/// <summary>
///     The references between feature folders. A feature folder is the namespace segment after <c>Features</c>, and the
///     folders of the same name in Api, Application, Infrastructure and Reviewing form one feature. A reference counts
///     when a type of one feature names a type of another feature in a signature, a base type or a method body.
/// </summary>
public sealed partial class FeatureDependencyTests
{
    private static readonly string[] AssemblyNames =
    [
        "MeisterDev.ProPR.Api",
        "MeisterDev.ProPR.Application",
        "MeisterDev.ProPR.Infrastructure",
        "MeisterDev.ProPR.Reviewing",
    ];

    // The references between features that lie in a cycle today. A change may remove an entry, and the test then asks
    // to remove it from the list. A reference that lies in a cycle and is missing here fails the test.
    private static readonly HashSet<string> KnownCycleReferences = new(StringComparer.Ordinal)
    {
        "Chat -> Licensing",
        "Chat -> PullRequestIndex",
        "Chat -> PullRequestView",
        "Chat -> Reviewing",
        "Chat -> UsageReporting",
        "Clients -> Crawling",
        "Clients -> Licensing",
        "Clients -> Providers",
        "Crawling -> Clients",
        "Crawling -> Licensing",
        "Crawling -> Providers",
        "Crawling -> ReviewArchive",
        "Crawling -> ThreadOwnership",
        "IdentityAndAccess -> Chat",
        "IdentityAndAccess -> Clients",
        "IdentityAndAccess -> Crawling",
        "IdentityAndAccess -> Licensing",
        "IdentityAndAccess -> Reviewing",
        "IdentityAndAccess -> TenantData",
        "IdentityAndAccess -> UsageStatistics",
        "Licensing -> IdentityAndAccess",
        "Licensing -> Providers",
        "PlatformAdminElevation -> IdentityAndAccess",
        "ProCursor -> Crawling",
        "ProCursor -> Providers",
        "Providers -> Clients",
        "Providers -> Crawling",
        "Providers -> IdentityAndAccess",
        "Providers -> Licensing",
        "Providers -> ProCursor",
        "Providers -> PullRequestIndex",
        "Providers -> PullRequestView",
        "Providers -> ReviewArchive",
        "Providers -> Reviewing",
        "Providers -> ThreadOwnership",
        "PullRequestIndex -> PlatformAdminElevation",
        "PullRequestView -> Chat",
        "PullRequestView -> IdentityAndAccess",
        "PullRequestView -> Licensing",
        "PullRequestView -> PlatformAdminElevation",
        "PullRequestView -> Providers",
        "PullRequestView -> PullRequestIndex",
        "PullRequestView -> ReviewArchive",
        "PullRequestView -> Reviewing",
        "PullRequestView -> ThreadOwnership",
        "ReviewArchive -> Providers",
        "Reviewing -> Clients",
        "Reviewing -> Crawling",
        "Reviewing -> IdentityAndAccess",
        "Reviewing -> Licensing",
        "Reviewing -> ProCursor",
        "Reviewing -> Providers",
        "Reviewing -> PullRequestIndex",
        "Reviewing -> ReviewArchive",
        "Reviewing -> ThreadOwnership",
        "TenantData -> Chat",
        "TenantData -> Reviewing",
        "ThreadOwnership -> ReviewArchive",
        "UsageReporting -> ProCursor",
        "UsageStatistics -> Licensing",
    };

    private static readonly Lazy<IReadOnlyList<FeatureReference>> References = new(ReadReferences);

    [Fact]
    public void TheApplicationLayer_HasNoCycleBetweenFeatures()
    {
        var application = References.Value
            .Where(reference => reference.FromAssembly == "MeisterDev.ProPR.Application" && reference.ToAssembly == "MeisterDev.ProPR.Application")
            .ToList();

        var inCycles = CycleReferences(application);

        Assert.True(inCycles.Count == 0, "The Application layer has references in a cycle:\n" + Describe(application, inCycles));
    }

    [Fact]
    public void TheReferencesInCycles_AreTheKnownOnes()
    {
        var inCycles = CycleReferences(References.Value);

        var added = inCycles.Where(key => !KnownCycleReferences.Contains(key)).Order(StringComparer.Ordinal).ToList();
        var removed = KnownCycleReferences.Where(key => !inCycles.Contains(key)).Order(StringComparer.Ordinal).ToList();

        Assert.True(
            added.Count == 0,
            "New references between features lie in a cycle. Reference the other feature through a type of a feature that " +
            "comes earlier, or move the type:\n" + Describe(References.Value, added.ToHashSet(StringComparer.Ordinal)));
        Assert.True(
            removed.Count == 0,
            "These references no longer lie in a cycle. Remove them from the list of known references:\n" + string.Join('\n', removed));
    }

    private static HashSet<string> CycleReferences(IReadOnlyCollection<FeatureReference> references)
    {
        var graph = references
            .GroupBy(reference => reference.From, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(reference => reference.To).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var component = StronglyConnectedComponents(graph);
        return references
            .Where(reference => component.TryGetValue(reference.From, out var from) && component.TryGetValue(reference.To, out var to) && from == to)
            .Select(reference => reference.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    // Tarjan's algorithm. Two features lie in the same cycle when they get the same component number.
    private static Dictionary<string, int> StronglyConnectedComponents(Dictionary<string, HashSet<string>> graph)
    {
        var nodes = graph.Keys.Concat(graph.Values.SelectMany(targets => targets)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var component = new Dictionary<string, int>(StringComparer.Ordinal);
        var counter = 0;
        var components = 0;

        void Visit(string node)
        {
            index[node] = low[node] = counter++;
            stack.Push(node);
            onStack.Add(node);
            foreach (var next in graph.GetValueOrDefault(node) ?? [])
            {
                if (!index.ContainsKey(next))
                {
                    Visit(next);
                    low[node] = Math.Min(low[node], low[next]);
                }
                else if (onStack.Contains(next))
                {
                    low[node] = Math.Min(low[node], index[next]);
                }
            }

            if (low[node] != index[node])
            {
                return;
            }

            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component[member] = components;
            } while (member != node);

            components++;
        }

        foreach (var node in nodes.Where(node => !index.ContainsKey(node)))
        {
            Visit(node);
        }

        return component;
    }

    private static string Describe(IEnumerable<FeatureReference> references, IReadOnlySet<string> keys)
    {
        return string.Join(
            '\n',
            references
                .Where(reference => keys.Contains(reference.Key))
                .GroupBy(reference => reference.Key, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"\"{group.Key}\", // " + string.Join(
                    ", ", group.Select(reference => $"{reference.FromType} uses {reference.ToType}").Distinct().Order().Take(3))));
    }

    private static IReadOnlyList<FeatureReference> ReadReferences()
    {
        _ = typeof(ProPRHost);
        var references = new List<FeatureReference>();
        foreach (var assembly in AssemblyNames.Select(Assembly.Load))
        {
            foreach (var type in assembly.GetTypes())
            {
                if (FeatureOf(type) is not { } from)
                {
                    continue;
                }

                foreach (var used in UsedTypes(type))
                {
                    if (FeatureOf(used) is { } to && to != from)
                    {
                        references.Add(
                            new FeatureReference(
                                from, to, assembly.GetName().Name!, used.Assembly.GetName().Name!, type.FullName!, used.FullName ?? used.Name));
                    }
                }
            }
        }

        return references;
    }

    private static string? FeatureOf(Type type)
    {
        var match = FeatureNamespace().Match(type.Namespace ?? string.Empty);
        return match.Success && AssemblyNames.Contains(type.Assembly.GetName().Name) ? match.Groups[1].Value : null;
    }

    private static IEnumerable<Type> UsedTypes(Type type)
    {
        const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var named = new List<Type>();
        if (type.BaseType is { } baseType)
        {
            named.Add(baseType);
        }

        named.AddRange(type.GetInterfaces());
        named.AddRange(GenericConstraints(type.IsGenericTypeDefinition ? type.GetGenericArguments() : []));
        named.AddRange(type.GetFields(Declared).Select(field => field.FieldType));
        named.AddRange(type.GetProperties(Declared).Select(property => property.PropertyType));
        foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            if (method is MethodInfo info)
            {
                named.Add(info.ReturnType);
            }

            named.AddRange(method.GetParameters().Select(parameter => parameter.ParameterType));
            named.AddRange(GenericConstraints(method.IsGenericMethodDefinition ? method.GetGenericArguments() : []));
            named.AddRange(TypesDeclaredInBody(method));
            named.AddRange(TypesInBody(method));
        }

        return named.SelectMany(Flatten).Distinct();
    }

    private static IEnumerable<Type> Flatten(Type type)
    {
        if (type.HasElementType)
        {
            foreach (var element in Flatten(type.GetElementType()!))
            {
                yield return element;
            }

            yield break;
        }

        if (type.IsGenericParameter)
        {
            yield break;
        }

        yield return type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (!type.IsGenericType)
        {
            yield break;
        }

        foreach (var argument in type.GetGenericArguments().SelectMany(Flatten))
        {
            yield return argument;
        }
    }

    // A constraint such as "where T : SomeType" names a type outside the signature and the body.
    private static IEnumerable<Type> GenericConstraints(Type[] parameters)
    {
        return parameters.SelectMany(parameter => parameter.GetGenericParameterConstraints());
    }

    // The types of the local variables and of the catch clauses of a method body. The IL does not name them: a catch
    // clause stands in the exception handling table, and a local variable in the local signature of the body.
    private static IEnumerable<Type> TypesDeclaredInBody(MethodBase method)
    {
        try
        {
            if (method.GetMethodBody() is not { } body)
            {
                return [];
            }

            var catchTypes = body.ExceptionHandlingClauses
                .Where(clause => clause.Flags == ExceptionHandlingClauseOptions.Clause)
                .Select(clause => clause.CatchType)
                .OfType<Type>();
            return body.LocalVariables.Select(local => local.LocalType).Concat(catchTypes).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or TypeLoadException or FileNotFoundException)
        {
            return [];
        }
    }

    // Reads the type, method and field tokens of the IL of a method body and returns the types they name.
    private static IEnumerable<Type> TypesInBody(MethodBase method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            il = null;
        }

        if (il is null)
        {
            yield break;
        }

        var typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var position = 0;
        while (position < il.Length)
        {
            OpCode code;
            if (il[position] == 0xFE)
            {
                code = TwoByteCodes[il[position + 1]];
                position += 2;
            }
            else
            {
                code = OneByteCodes[il[position]];
                position++;
            }

            switch (code.OperandType)
            {
                case OperandType.InlineType or OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok:
                    var token = BitConverter.ToInt32(il, position);
                    foreach (var named in Resolve(method.Module, token, typeArguments, methodArguments))
                    {
                        yield return named;
                    }

                    position += 4;
                    break;
                case OperandType.InlineSwitch:
                    position += 4 + (BitConverter.ToInt32(il, position) * 4);
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    position += 8;
                    break;
                default:
                    position += 4;
                    break;
            }
        }
    }

    private static IEnumerable<Type> Resolve(Module module, int token, Type[]? typeArguments, Type[]? methodArguments)
    {
        MemberInfo? member;
        try
        {
            member = module.ResolveMember(token, typeArguments, methodArguments);
        }
        catch (Exception ex) when (ex is ArgumentException or BadImageFormatException or TypeLoadException or FileNotFoundException)
        {
            yield break;
        }

        switch (member)
        {
            case Type type:
                yield return type;
                break;
            case MethodBase called:
                if (called.DeclaringType is { } owner)
                {
                    yield return owner;
                }

                if (called is MethodInfo { IsGenericMethod: true } generic)
                {
                    foreach (var argument in generic.GetGenericArguments())
                    {
                        yield return argument;
                    }
                }

                break;
            case FieldInfo field when field.DeclaringType is { } fieldOwner:
                yield return fieldOwner;
                break;
        }
    }

    private static readonly OpCode[] OneByteCodes = OpCodeTable(single: true);

    private static readonly OpCode[] TwoByteCodes = OpCodeTable(single: false);

    private static OpCode[] OpCodeTable(bool single)
    {
        var table = new OpCode[256];
        foreach (var code in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (OpCode)field.GetValue(null)!))
        {
            var value = (ushort)code.Value;
            if (single && code.Size == 1)
            {
                table[value] = code;
            }
            else if (!single && code.Size == 2)
            {
                table[value & 0xFF] = code;
            }
        }

        return table;
    }

    [GeneratedRegex(@"^MeisterDev\.ProPR\.\w+\.Features\.(\w+)")]
    private static partial Regex FeatureNamespace();

    private sealed record FeatureReference(string From, string To, string FromAssembly, string ToAssembly, string FromType, string ToType)
    {
        public string Key => $"{this.From} -> {this.To}";
    }
}
