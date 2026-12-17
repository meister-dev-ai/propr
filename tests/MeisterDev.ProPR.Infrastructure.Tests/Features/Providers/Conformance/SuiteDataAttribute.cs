// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using Xunit.Sdk;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>Supplies the rows of a theory from an instance property of the test class that runs the theory.</summary>
/// <remarks>
///     <c>MemberData</c> reads a static member of the class that declares the theory. The shared suites declare the theories
///     in an abstract class, and the rows depend on the platform of the derived class, so the rows come from an instance of
///     the derived class.
/// </remarks>
/// <param name="property">The name of the property, which returns one value for each row or an array for a row of several values.</param>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class SuiteDataAttribute(string property) : DataAttribute
{
    /// <inheritdoc />
    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        ArgumentNullException.ThrowIfNull(testMethod);
        var suite = testMethod.ReflectedType!;
        var rows = suite.GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ??
                   throw new InvalidOperationException($"{suite.Name} has no property {property}.");
        return ((System.Collections.IEnumerable)rows.GetValue(Activator.CreateInstance(suite))!)
            .Cast<object>()
            .Select(row => row as object[] ?? [row]);
    }
}
