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
        "Chat -> PullRequestView",
        "Chat -> Reviewing",
        "Chat -> UsageReporting",
        "Clients -> Crawling",
        "Clients -> Licensing",
        "Clients -> Providers",
        "Crawling -> Licensing",
        "Crawling -> Providers",
        "Licensing -> Providers",
        "ProCursor -> Crawling",
        "ProCursor -> Providers",
        "Providers -> Clients",
        "Providers -> Crawling",
        "Providers -> Licensing",
        "Providers -> ProCursor",
        "Providers -> PullRequestView",
        "Providers -> Reviewing",
        "PullRequestView -> Chat",
        "PullRequestView -> Licensing",
        "PullRequestView -> Reviewing",
        "Reviewing -> Clients",
        "Reviewing -> Crawling",
        "Reviewing -> Licensing",
        "Reviewing -> ProCursor",
        "Reviewing -> Providers",
        "UsageReporting -> ProCursor",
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

    // The size of the cycles in each layer today. The largest cycle is the largest strongly connected component, so it
    // can consist of several shorter cycles. A layer holds the references that its own types make, to a feature in
    // any layer. A change may lower a value, and the test then asks to lower the entry. A layer above its entry fails.
    private static readonly Dictionary<string, LayerBaseline> KnownLayerCycles = new(StringComparer.Ordinal)
    {
        { "All", new LayerBaseline(FeaturesInLargestCycle: 9, MutualPairs: 6) },
        { "Api", new LayerBaseline(FeaturesInLargestCycle: 0, MutualPairs: 0) },
        { "Application", new LayerBaseline(FeaturesInLargestCycle: 0, MutualPairs: 0) },
        { "Infrastructure", new LayerBaseline(FeaturesInLargestCycle: 9, MutualPairs: 6) },
        { "Reviewing", new LayerBaseline(FeaturesInLargestCycle: 2, MutualPairs: 1) },
    };

    [Fact]
    public void TheCyclesOfEachLayer_DoNotGrow()
    {
        var measurements = Layers.Select(layer => Measure(layer, LayerReferences(layer))).ToList();
        if (Environment.GetEnvironmentVariable("FEATURE_CYCLES_REPORT") is { Length: > 0 } reportPath)
        {
            File.WriteAllText(reportPath, Report(measurements));
        }

        var grown = measurements
            .Where(measurement => !KnownLayerCycles.TryGetValue(measurement.Layer, out var known) ||
                                  measurement.FeaturesInLargestCycle > known.FeaturesInLargestCycle ||
                                  measurement.MutualPairs.Count > known.MutualPairs)
            .Select(measurement =>
                $"{measurement.Layer}: {measurement.FeaturesInLargestCycle} features in the largest cycle, {measurement.MutualPairs.Count} mutual pairs")
            .ToList();
        var shrunk = measurements
            .Where(measurement => KnownLayerCycles.TryGetValue(measurement.Layer, out var known) &&
                                  (measurement.FeaturesInLargestCycle < known.FeaturesInLargestCycle || measurement.MutualPairs.Count < known.MutualPairs))
            .Select(measurement =>
                $"{{ \"{measurement.Layer}\", new LayerBaseline(FeaturesInLargestCycle: {measurement.FeaturesInLargestCycle}, MutualPairs: {measurement.MutualPairs.Count}) }},")
            .ToList();

        Assert.True(grown.Count == 0, "The cycles between features grew:\n" + string.Join('\n', grown) + "\n\n" + Report(measurements));
        Assert.True(shrunk.Count == 0, "The cycles between features shrank. Lower the entries of the layers:\n" + string.Join('\n', shrunk));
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

    [Fact]
    public void Measure_OfAChain_FindsNoCycleAndOrdersTheReferencedFeatureFirst()
    {
        var measurement = Measure("Test", [Reference("C", "B"), Reference("B", "A")]);

        Assert.Equal(3, measurement.Features);
        Assert.Equal(0, measurement.FeaturesInLargestCycle);
        Assert.Empty(measurement.MutualPairs);
        Assert.Empty(measurement.AgainstOrder);
        Assert.Equal(["A", "B", "C"], measurement.Order);
    }

    [Fact]
    public void Measure_OfACycleWithoutAMutualPair_CountsItsFeaturesAndOneReferenceAgainstTheOrder()
    {
        var measurement = Measure("Test", [Reference("A", "B"), Reference("B", "C"), Reference("C", "A"), Reference("D", "A")]);

        Assert.Equal(4, measurement.Features);
        Assert.Equal(3, measurement.FeaturesInLargestCycle);
        Assert.Equal(["A -> B", "B -> C", "C -> A"], measurement.CycleReferences.Select(pair => pair.Key));
        Assert.Empty(measurement.MutualPairs);
        Assert.Equal(1, Assert.Single(measurement.AgainstOrder).Count);
    }

    [Fact]
    public void Measure_OfAMutualPair_PutsTheFewerReferencesAgainstTheOrder()
    {
        var measurement = Measure("Test", [Reference("A", "B"), Reference("A", "B"), Reference("B", "A")]);

        Assert.Equal(2, measurement.FeaturesInLargestCycle);
        Assert.Equal(["A <-> B (2/1)"], measurement.MutualPairs);
        Assert.Equal(["B", "A"], measurement.Order);
        Assert.Equal(("B -> A", 1), Assert.Single(measurement.AgainstOrder));
    }

    [Fact]
    public void Measure_OfTwoSeparateCycles_ReportsTheLargerOne()
    {
        var measurement = Measure(
            "Test",
            [Reference("A", "B"), Reference("B", "A"), Reference("C", "D"), Reference("D", "E"), Reference("E", "C")]);

        Assert.Equal(3, measurement.FeaturesInLargestCycle);
        Assert.Equal(["C -> D", "D -> E", "E -> C"], measurement.CycleReferences.Select(pair => pair.Key));
        Assert.Equal(["A <-> B (1/1)"], measurement.MutualPairs);
    }

    private static FeatureReference Reference(string from, string to)
    {
        return new FeatureReference(from, to, "Test", "Test", from + "Type", to + "Type");
    }

    private static readonly string[] Layers = ["All", .. AssemblyNames.Select(name => name["MeisterDev.ProPR.".Length..])];

    private static IReadOnlyList<FeatureReference> LayerReferences(string layer)
    {
        return layer == "All"
            ? References.Value
            : References.Value.Where(reference => reference.FromAssembly == "MeisterDev.ProPR." + layer).ToList();
    }

    private static LayerMeasurement Measure(string layer, IReadOnlyList<FeatureReference> references)
    {
        var weights = references
            .GroupBy(reference => (reference.From, reference.To))
            .ToDictionary(group => group.Key, group => group.Count());
        var graph = weights.Keys
            .GroupBy(edge => edge.From, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.To).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var component = StronglyConnectedComponents(graph);
        var largestCycle = component
            .GroupBy(entry => entry.Value)
            .Where(group => group.Count() > 1)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal))
            .FirstOrDefault() ?? [];
        var cycleReferences = weights
            .Where(edge => largestCycle.Contains(edge.Key.From) && largestCycle.Contains(edge.Key.To))
            .OrderBy(edge => edge.Key.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.Key.To, StringComparer.Ordinal)
            .Select(edge => (Key: $"{edge.Key.From} -> {edge.Key.To}", Count: edge.Value))
            .ToList();
        var mutualPairs = weights.Keys
            .Where(edge => string.CompareOrdinal(edge.From, edge.To) < 0 && weights.ContainsKey((edge.To, edge.From)))
            .Select(edge => $"{edge.From} <-> {edge.To} ({weights[edge]}/{weights[(edge.To, edge.From)]})")
            .Order(StringComparer.Ordinal)
            .ToList();
        var order = FeatureOrder(weights);
        var position = order.Select((feature, index) => (feature, index)).ToDictionary(entry => entry.feature, entry => entry.index, StringComparer.Ordinal);
        var against = weights
            .Where(edge => position[edge.Key.To] > position[edge.Key.From])
            .OrderByDescending(edge => edge.Value)
            .ThenBy(edge => edge.Key.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.Key.To, StringComparer.Ordinal)
            .Select(edge => (Key: $"{edge.Key.From} -> {edge.Key.To}", Count: edge.Value))
            .ToList();
        return new LayerMeasurement(
            layer,
            position.Count,
            references.Count,
            largestCycle.Count,
            mutualPairs,
            order,
            against,
            cycleReferences);
    }

    // An order of the features in which a feature comes after the features it references, with as few references
    // against the order as the heuristic finds. The greedy order of Eades, Lin and Smyth places sinks first and
    // sources last; moving single features to their best position then improves it until no move helps. Finding the
    // best order is NP-hard, so the count is an upper bound of the references that a redesign has to turn around.
    private static IReadOnlyList<string> FeatureOrder(IReadOnlyDictionary<(string From, string To), int> weights)
    {
        var remaining = weights.Keys.SelectMany(edge => new[] { edge.From, edge.To }).ToHashSet(StringComparer.Ordinal);
        var first = new List<string>();
        var last = new List<string>();
        int Out(string node) => weights.Where(edge => edge.Key.From == node && edge.Key.To != node && remaining.Contains(edge.Key.To)).Sum(edge => edge.Value);
        int In(string node) => weights.Where(edge => edge.Key.To == node && edge.Key.From != node && remaining.Contains(edge.Key.From)).Sum(edge => edge.Value);
        while (remaining.Count > 0)
        {
            var sink = remaining.Order(StringComparer.Ordinal).FirstOrDefault(node => Out(node) == 0);
            if (sink is not null)
            {
                first.Add(sink);
                remaining.Remove(sink);
                continue;
            }

            var source = remaining.Order(StringComparer.Ordinal).FirstOrDefault(node => In(node) == 0);
            if (source is not null)
            {
                last.Insert(0, source);
                remaining.Remove(source);
                continue;
            }

            var next = remaining.OrderBy(node => In(node) - Out(node)).ThenBy(node => node, StringComparer.Ordinal).First();
            first.Add(next);
            remaining.Remove(next);
        }

        var order = first.Concat(last).ToList();

        int Cost(IReadOnlyList<string> candidate)
        {
            var index = candidate.Select((feature, at) => (feature, at)).ToDictionary(entry => entry.feature, entry => entry.at, StringComparer.Ordinal);
            return weights.Where(edge => index[edge.Key.To] > index[edge.Key.From]).Sum(edge => edge.Value);
        }

        var cost = Cost(order);
        var improved = true;
        while (improved)
        {
            improved = false;
            foreach (var feature in order.ToList())
            {
                var without = order.Where(other => other != feature).ToList();
                for (var at = 0; at <= without.Count; at++)
                {
                    var candidate = without.Take(at).Append(feature).Concat(without.Skip(at)).ToList();
                    var candidateCost = Cost(candidate);
                    if (candidateCost < cost)
                    {
                        order = candidate;
                        cost = candidateCost;
                        improved = true;
                    }
                }
            }
        }

        return order;
    }

    private static string Report(IEnumerable<LayerMeasurement> measurements)
    {
        var report = new System.Text.StringBuilder();
        report.AppendLine(
            "| Layer | Features with references | References | Features in the largest cycle | Mutual pairs | Pairs against the order | References against the order |");
        report.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        var list = measurements.ToList();
        foreach (var measurement in list)
        {
            report.AppendLine(
                $"| {measurement.Layer} | {measurement.Features} | {measurement.References} | {measurement.FeaturesInLargestCycle} | " +
                $"{measurement.MutualPairs.Count} | {measurement.AgainstOrder.Count} | {measurement.AgainstOrder.Sum(pair => pair.Count)} |");
        }

        report.AppendLine();
        report.AppendLine(
            "The largest cycle is the largest strongly connected component: the features that all reach each other through " +
            "references. It can consist of several shorter cycles. Features without a reference to or from another feature are not counted.");

        foreach (var measurement in list)
        {
            report.AppendLine();
            report.AppendLine($"## {measurement.Layer}");
            report.AppendLine();
            report.AppendLine("Order: " + string.Join(", ", measurement.Order));
            report.AppendLine();
            report.AppendLine("Mutual pairs (references each way): " + string.Join("; ", measurement.MutualPairs));
            report.AppendLine();
            report.AppendLine(
                "References between the features of the largest cycle: " +
                string.Join("; ", measurement.CycleReferences.Select(pair => $"{pair.Key} ({pair.Count})")));
            report.AppendLine();
            report.AppendLine("References against the order, with up to three of the referencing types:");
            foreach (var (key, count) in measurement.AgainstOrder)
            {
                var examples = LayerReferences(measurement.Layer)
                    .Where(reference => reference.Key == key)
                    .Select(reference => $"{reference.FromType} uses {reference.ToType}")
                    .Distinct()
                    .Order(StringComparer.Ordinal)
                    .Take(3);
                report.AppendLine($"- {key}: {count} ({string.Join("; ", examples)})");
            }
        }

        return report.ToString();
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

    private sealed record LayerBaseline(int FeaturesInLargestCycle, int MutualPairs);

    private sealed record LayerMeasurement(
        string Layer,
        int Features,
        int References,
        int FeaturesInLargestCycle,
        IReadOnlyList<string> MutualPairs,
        IReadOnlyList<string> Order,
        IReadOnlyList<(string Key, int Count)> AgainstOrder,
        IReadOnlyList<(string Key, int Count)> CycleReferences);

    private sealed record FeatureReference(string From, string To, string FromAssembly, string ToAssembly, string FromType, string ToType)
    {
        public string Key => $"{this.From} -> {this.To}";
    }
}
