// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using Xunit.Sdk;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The suite of one provider interface on one platform, as the completeness test finds it.</summary>
internal interface IProviderConformanceSuite
{
    /// <summary>The interface whose documented behaviour the suite checks.</summary>
    Type Contract { get; }

    /// <summary>The class that the suite runs, whose namespace gives the platform.</summary>
    Type Implementation { get; }
}

/// <summary>
///     The shared cases of a provider interface. One abstract class per interface holds the cases, and one derived class per
///     platform supplies the implementation and the answers of the platform. xUnit runs the inherited cases in every derived
///     class, so a case exists on every platform or on none.
/// </summary>
/// <remarks>
///     A case checks the behaviour that the XML documentation of the interface describes for every provider. The format of the
///     requests of a platform belongs to the tests of that platform.
/// </remarks>
/// <typeparam name="TContract">The provider interface.</typeparam>
public abstract class ProviderConformanceTests<TContract> : IProviderConformanceSuite
    where TContract : class
{
    private readonly Lazy<(TContract Subject, InterfaceCallRecorder<TContract> Recorder)> _recorded;

    /// <summary>Prepares the suite. The implementation is created at its first use, after the fields of the derived class.</summary>
    protected ProviderConformanceTests() => this._recorded = new(() => InterfaceCallRecorder<TContract>.Around(this.CreateSubject()));

    /// <summary>The implementation under test. Every case calls it through this property, which records the called members.</summary>
    protected TContract Subject => this._recorded.Value.Subject;

    Type IProviderConformanceSuite.Contract => typeof(TContract);

    Type IProviderConformanceSuite.Implementation => this.CreateSubject().GetType();

    /// <summary>Creates the implementation of the platform with the scripted answers of the derived class.</summary>
    protected abstract TContract CreateSubject();

    /// <summary>A new member of the interface fails this test until a shared case calls it.</summary>
    /// <remarks>
    ///     The test runs the cases itself, each in an instance of its own, until every member was called. It does not read a
    ///     record of other test runs, so its result is the same when a filter selects this test alone. A test that the class of a
    ///     platform declares does not count, because the other platforms do not run it, and a skipped case checks nothing.
    /// </remarks>
    [Fact]
    public async Task EveryMemberOfTheInterface_IsCalledByACase()
    {
        var uncalled = typeof(TContract).GetInterfaces().Append(typeof(TContract)).SelectMany(type => type.GetMethods()).ToHashSet();
        foreach (var (method, arguments) in this.Cases())
        {
            if (uncalled.Count == 0)
            {
                break;
            }

            var suite = (ProviderConformanceTests<TContract>)Activator.CreateInstance(this.GetType())!;
            try
            {
                if (method.Invoke(suite, BindingFlags.DoNotWrapExceptions, null, arguments, null) is Task run)
                {
                    await run;
                }
            }
            catch (Exception)
            {
                // A failing case fails in its own test. This test needs only the calls that the case made.
            }

            if (suite._recorded.IsValueCreated)
            {
                uncalled.ExceptWith(suite._recorded.Value.Recorder.Calls);
            }
        }

        Assert.True(
            uncalled.Count == 0,
            $"No shared case of {this.GetType().Name} calls {string.Join(", ", uncalled.Select(member => member.Name))} of {typeof(TContract).Name}. " +
            "Add a case to the shared suite of the interface.");
    }

    private IEnumerable<(MethodInfo Method, object[]? Arguments)> Cases()
    {
        var tests = this.GetType()
            .GetMethods()
            .Where(method => method.DeclaringType is { IsAbstract: true } && method.GetCustomAttribute<FactAttribute>() is { Skip: null })
            .Where(method => method.Name != nameof(this.EveryMemberOfTheInterface_IsCalledByACase));
        foreach (var test in tests)
        {
            if (test.GetParameters().Length == 0)
            {
                yield return (test, null);
                continue;
            }

            foreach (var row in test.GetCustomAttributes<DataAttribute>().SelectMany(data => data.GetData(test)))
            {
                yield return (test, row);
            }
        }
    }
}
