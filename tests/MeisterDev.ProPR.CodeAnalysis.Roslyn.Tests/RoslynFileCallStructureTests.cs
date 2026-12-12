// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.CodeAnalysis.Roslyn.Tests;

public sealed class RoslynFileCallStructureTests
{
    [Fact]
    public async Task FindsInvocationsAndConstructionWithoutCountingDeclarationsOrNonCalls()
    {
        const string source = """
                              class Caller
                              {
                                  void Run(Service? service)
                                  {
                                      Local();
                                      service?.Dispatch<int>();
                                      Service.Static();
                                      var built = new Package.Service();
                                      var callback = service?.Action;
                                      var text = "FakeCall()";
                                      // OtherFakeCall();
                                      Inspect(nameof(Service));
                                  }

                                  void Local() { }
                              }
                              """;

        var structure = await AnalyzeAsync(source);

        Assert.Equal(["Caller", "Local", "Run"], structure.CallableNames.Order(StringComparer.Ordinal));
        Assert.Equal(["Local", "Dispatch", "Static", "Service", "Inspect"], structure.CallNames);
    }

    [Fact]
    public async Task KeepsRepeatedCallsAndCallsInsideInterpolation()
    {
        var structure = await AnalyzeAsync("""var value = $"{Get()} {Get()}";""");

        Assert.Empty(structure.CallableNames);
        Assert.Equal(["Get", "Get"], structure.CallNames);
    }

    [Fact]
    public async Task HonorsTheStructuralParserSizeBound()
    {
        var structure = await AnalyzeAsync("class Sample { void Run() => Target(); }", maxBytes: 10);

        Assert.Empty(structure.CallableNames);
        Assert.Empty(structure.CallNames);
    }

    [Theory]
    [InlineData("Service field = new();")]
    [InlineData("Service Property { get; } = new();")]
    [InlineData("void Run() { Service local = (new()); }")]
    [InlineData("Service Run() => new();")]
    [InlineData("Service Run() { return new(); }")]
    [InlineData("async Task<Service> Run() { return new(); }")]
    [InlineData("async System.Threading.Tasks.ValueTask<Service> Run() => new();")]
    [InlineData("void Run() { async Task<Service> Local() => new(); }")]
    [InlineData("Service Property { get { return new(); } }")]
    [InlineData("Service this[int key] { get => new(); }")]
    public async Task FindsTargetTypedConstructionFromTheDeclaredType(string declaration)
    {
        var structure = await AnalyzeAsync("class Caller { " + declaration + " }");

        Assert.Equal(["Service"], structure.CallNames);
        Assert.Equal([new FileCallReference("Service", "Service")], structure.CallReferences);
    }

    [Theory]
    [InlineData("void Run(Action Refresh) => Refresh();")]
    [InlineData("void Run(Action callback) { var Refresh = callback; Refresh(); }")]
    [InlineData("Action Refresh; void Run() => Refresh();")]
    [InlineData("Action Refresh; void Run() => this.Refresh();")]
    public async Task DoesNotMatchDelegateBindingsToMethodsByName(string declaration)
    {
        var structure = await AnalyzeAsync("class Caller { " + declaration + " }");

        Assert.Equal(["Refresh"], structure.CallNames);
        Assert.Empty(structure.CallReferences!);
    }

    [Theory]
    [InlineData("class Child : Base { void Run() => this.Refresh(); }", "Base")]
    [InlineData("class Child : Base { void Run() => this.Refresh(); void Refresh() {} }", "Child")]
    [InlineData("partial class Child : Base { void Run() => this.Refresh(); }", "Child")]
    [InlineData("class Child : Base { void Run() => this.Refresh(); new void Refresh() {} }", "Child")]
    public async Task ResolvesThisCallsToTheirKnownDeclaringType(string source, string owner)
    {
        var structure = await AnalyzeAsync(source);

        Assert.Equal([new FileCallReference("Refresh", owner)], structure.CallReferences);
    }

    [Fact]
    public async Task ResolvesNamesQualifiedByANamespaceAlias()
    {
        var structure = await AnalyzeAsync(
            """
            extern alias External;
            using Lib = global::Library;
            using Library = DifferentNamespace;
            class Caller
            {
                Lib::Service Field = new();
                void Run()
                {
                    var service = new Lib::Service();
                    Lib::Outer.Service.Refresh();
                    var absolute = new global::Library.Service();
                    var external = new External::Service();
                }
            }
            """);

        Assert.Equal(
            [
                new FileCallReference("Service", "Library.Service"),
                new FileCallReference("Service", "Library.Service"),
                new FileCallReference("Refresh", "Library.Outer.Service"),
                new FileCallReference("Service", "Library.Service"),
            ],
            structure.CallReferences);
    }

    [Fact]
    public async Task ResolvesTheAliasInTheEnclosingNamespace()
    {
        var structure = await AnalyzeAsync(
            """
            using Target = First.Service;
            namespace Outer
            {
                using Target = Second.Service;
                class Caller
                {
                    Target Create() => new();
                    void Run() => Target.Execute();
                }
            }
            class Other { void Run() => Target.Execute(); }
            """);

        Assert.Equal(
            [
                new FileCallReference("Service", "Second.Service"),
                new FileCallReference("Execute", "Second.Service"),
                new FileCallReference("Execute", "First.Service"),
            ],
            structure.CallReferences);
    }

    [Fact]
    public async Task PropagatesCallerCancellation()
    {
        var cancellation = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AnalyzeAsync("class Caller { void Run() => Other(); }", ct: cancellation));
    }

    private static Task<FileCallStructure> AnalyzeAsync(string source, int maxBytes = 512_000, CancellationToken ct = default)
    {
        var analyzer = new RoslynSyntaxStructuralAnalyzer(
            Options.Create(new AiReviewOptions { StructuralParseTimeoutMs = 5_000, MaxStructuralParseBytes = maxBytes }),
            NullLogger<RoslynSyntaxStructuralAnalyzer>.Instance);
        return analyzer.GetFileCallStructureAsync(new StructuralParseRequest("src/Caller.cs", SupportedLanguage.CSharp, source, []), ct);
    }
}
