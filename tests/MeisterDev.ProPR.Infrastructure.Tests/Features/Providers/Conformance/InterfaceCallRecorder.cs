// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>Passes every call of an interface to an implementation and records which members of the interface were called.</summary>
/// <remarks>
///     The record comes from the calls themselves. An attribute on a test that names the covered member would stay correct
///     only as long as someone maintains it.
/// </remarks>
/// <typeparam name="TContract">The interface.</typeparam>
internal class InterfaceCallRecorder<TContract> : DispatchProxy
    where TContract : class
{
    private readonly HashSet<MethodInfo> _calls = [];
    private TContract? _implementation;

    /// <summary>The members that were called, with a property as its accessor.</summary>
    public IReadOnlyCollection<MethodInfo> Calls => this._calls;

    /// <summary>Wraps an implementation of the interface.</summary>
    /// <param name="implementation">The implementation that answers the calls.</param>
    public static (TContract Subject, InterfaceCallRecorder<TContract> Recorder) Around(TContract implementation)
    {
        var subject = Create<TContract, InterfaceCallRecorder<TContract>>();
        var recorder = (InterfaceCallRecorder<TContract>)(object)subject;
        recorder._implementation = implementation;
        return (subject, recorder);
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        this._calls.Add(targetMethod);

        // The caller receives an exception of the implementation unchanged, as it does without the recorder.
        return targetMethod.Invoke(this._implementation, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
