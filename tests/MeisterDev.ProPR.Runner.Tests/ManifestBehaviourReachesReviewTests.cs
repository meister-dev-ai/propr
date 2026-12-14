// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using MeisterDev.ProPR.Runner.Contracts;
using MeisterDev.ProPR.Runner.Execution;

namespace MeisterDev.ProPR.Runner.Tests;

/// <summary>
///     A runner has no client record, so every per-client decision reaches its review through the behaviour section of
///     the manifest. A member of that section that the runner does not apply leaves the review on the default and
///     raises no error, so this test changes each member on its own and requires the review context or the review job
///     to change with it.
/// </summary>
public sealed class ManifestBehaviourReachesReviewTests
{
    // The values a runner falls back to when a manifest carries no behaviour section.
    private static readonly RunnerReviewBehaviour Baseline = new(false, true, null, null);

    public static TheoryData<string> BehaviourMembers()
    {
        var data = new TheoryData<string>();
        foreach (var parameter in BehaviourConstructor().GetParameters())
        {
            data.Add(parameter.Name!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BehaviourMembers))]
    public async Task EveryBehaviourMember_ChangesTheReviewOfTheRunner(string member)
    {
        var baseline = await SnapshotAsync(Baseline);
        var unstable = (await SnapshotAsync(Baseline))
            .Where(entry => !Equals(entry.Value, baseline[entry.Key]))
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);

        var variant = await SnapshotAsync(WithChangedMember(member));

        var changed = variant
            .Where(entry => !unstable.Contains(entry.Key) && !Equals(entry.Value, baseline[entry.Key]))
            .Select(entry => entry.Key)
            .ToList();
        Assert.True(changed.Count > 0, $"The manifest member {member} changes neither the review context nor the review job of the runner.");
    }

    private static ConstructorInfo BehaviourConstructor()
    {
        return typeof(RunnerReviewBehaviour).GetConstructors().Single();
    }

    private static RunnerReviewBehaviour WithChangedMember(string member)
    {
        var parameters = BehaviourConstructor().GetParameters();
        var arguments = parameters
            .Select(parameter =>
                typeof(RunnerReviewBehaviour).GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!
                    .GetValue(Baseline))
            .ToArray();
        var index = Array.FindIndex(parameters, parameter => parameter.Name == member);
        arguments[index] = ChangedValue(parameters[index].ParameterType, arguments[index]);
        return (RunnerReviewBehaviour)BehaviourConstructor().Invoke(arguments);
    }

    private static object ChangedValue(Type type, object? current)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(bool))
        {
            return current is not true;
        }

        if (underlying == typeof(int))
        {
            return 4321;
        }

        if (underlying == typeof(float))
        {
            return 0.37f;
        }

        if (underlying == typeof(string))
        {
            return "changed-by-the-manifest";
        }

        throw new NotSupportedException($"Add a changed value for a behaviour member of type {type}.");
    }

    private static async Task<Dictionary<string, object?>> SnapshotAsync(RunnerReviewBehaviour behaviour)
    {
        var manifest = RunnerManifests.Sample() with { Behaviour = behaviour };
        var context = await ManifestReasoningCaptureTests.BuildContextFromManifestAsync(manifest);
        var job = RunnerReviewSubject.BuildJob(manifest);

        return ScalarMembers(context, "context.").Concat(ScalarMembers(job, "job.")).ToDictionary(StringComparer.Ordinal);
    }

    private static IEnumerable<KeyValuePair<string, object?>> ScalarMembers(object target, string prefix)
    {
        return target.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0 && IsScalar(property.PropertyType))
            .Select(property => KeyValuePair.Create(prefix + property.Name, property.GetValue(target)));
    }

    private static bool IsScalar(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(decimal) ||
               underlying == typeof(Guid);
    }
}
