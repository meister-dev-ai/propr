// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.CodeAnalysis.TreeSitter.Tests;

public sealed class TreeSitterFileCallStructureTests
{
    [Theory]
    [InlineData("a.ts", SupportedLanguage.TypeScript, "export const work = () => client.execute<Result>();", "work", "execute")]
    [InlineData("a.tsx", SupportedLanguage.Tsx, "export const work = () => <div>{bus.execute()}</div>;", "work", "execute")]
    [InlineData("a.js", SupportedLanguage.JavaScript, "function work() { return client?.execute(); }", "work", "execute")]
    [InlineData("a.py", SupportedLanguage.Python, "def work():\n    return client.execute()\n", "work", "execute")]
    [InlineData("a.go", SupportedLanguage.Go, "package p\nfunc work() { client.execute() }", "work", "execute")]
    [InlineData("A.java", SupportedLanguage.Java, "class A { void work() { client.execute(); } }", "work", "execute")]
    [InlineData("a.rb", SupportedLanguage.Ruby, "def work\n  client.execute()\nend", "work", "execute")]
    public async Task FindsDefinitionsAndActualCalls(string path, SupportedLanguage language, string source, string definition, string call)
    {
        var structure = await AnalyzeAsync(path, language, source);

        Assert.Contains(definition, structure.CallableNames);
        Assert.Equal([call], structure.CallNames);
    }

    [Fact]
    public async Task DoesNotCountCommentStringMemberReferenceOrDefinitionAsACall()
    {
        const string source = """
                              // hidden();
                              class Service {}
                              function test() {
                                  const text = "hidden()";
                                  const ref = client.hidden;
                                  return new Service();
                              }
                              """;
        var structure = await AnalyzeAsync("a.ts", SupportedLanguage.TypeScript, source);

        Assert.Contains("Service", structure.CallableNames);
        Assert.Equal(["Service"], structure.CallNames);
    }

    [Theory]
    [InlineData("import service\nservice.refresh()", "service", "refresh", null)]
    [InlineData("import service as svc\n(svc.refresh)()", "service", "refresh", null)]
    [InlineData("import pkg.service\npkg.service.refresh()", "pkg.service", "refresh", null)]
    [InlineData("from . import service as svc\nsvc.refresh()", ".service", "refresh", ".")]
    [InlineData("from .service import refresh as update\nupdate()", ".service", "refresh", null)]
    [InlineData("def run():\n    import service\n    service.refresh()", "service", "refresh", null)]
    public async Task ResolvesPythonCallsThroughExplicitImports(string source, string module, string callable, string? fallbackModule)
    {
        var structure = await AnalyzeAsync("a.py", SupportedLanguage.Python, source);

        Assert.Equal([new FileCallReference(callable, ModuleSpecifier: module) { FallbackModuleSpecifier = fallbackModule }], structure.CallReferences);
    }

    [Theory]
    [InlineData("import service\nservice.Service.refresh()", "service", "Service")]
    [InlineData("import pkg\nimport pkg.service\npkg.service.Service.refresh()", "pkg.service", "Service")]
    [InlineData("import pkg.service as client\nclient.Nested.Service.refresh()", "pkg.service", "Nested.Service")]
    public async Task ResolvesTheLongestImportedPythonQualifier(string source, string module, string owner)
    {
        var structure = await AnalyzeAsync("a.py", SupportedLanguage.Python, source);

        Assert.Equal([new FileCallReference("refresh", Owner: owner, ModuleSpecifier: module)], structure.CallReferences);
    }

    [Theory]
    [InlineData("import service\nitems = [service for service in service.items()]", "service", "items")]
    [InlineData(
        "import service\nclass View:\n    import local as service\n    items = [service.render() for value in service.items()]",
        "service", "render")]
    public async Task ResolvesPythonImportsInTheComprehensionEvaluationScope(string source, string module, string callable)
    {
        var structure = await AnalyzeAsync("a.py", SupportedLanguage.Python, source);

        Assert.Contains(new FileCallReference(callable, ModuleSpecifier: module), structure.CallReferences!);
    }

    [Theory]
    [InlineData("def run(refresh):\n    refresh()")]
    [InlineData("def run(*refresh):\n    refresh()")]
    [InlineData("def run(refresh: Callback):\n    (refresh)()")]
    [InlineData("def run(refresh: Callback = fallback):\n    refresh()")]
    [InlineData("def run():\n    refresh()\n    refresh = callback")]
    [InlineData("import service\ndef run(service):\n    service.refresh()")]
    [InlineData("import service\nservice = another_object\nservice.refresh()")]
    [InlineData("import pkg.service\npkg.services.refresh()")]
    [InlineData("from service import *\nrefresh()")]
    public async Task DoesNotEmitPythonCrossFileEdgesForLocalBindings(string source)
    {
        var structure = await AnalyzeAsync("a.py", SupportedLanguage.Python, source);

        Assert.Single(structure.CallNames);
        Assert.Empty(structure.CallReferences!);
    }

    [Theory]
    [InlineData("import { run } from './service'; (run)();", "run", "./service", false)]
    [InlineData("import * as svc from './service'; ((svc).run)();", "run", "./service", false)]
    [InlineData("import executor from './executor'; new Promise((executor));", "default", "./executor", true)]
    public async Task RecognizesParenthesizedImportsAndConstructorCallbacks(string source, string name, string module, bool valueArgument)
    {
        var structure = await AnalyzeAsync("a.js", SupportedLanguage.JavaScript, source);

        Assert.Equal(
            [new FileCallReference(name, ModuleSpecifier: module, IsValueArgument: valueArgument)],
            structure.CallReferences!.Where(reference => reference.ModuleSpecifier is not null));
    }

    [Theory]
    [InlineData("register(handlers['onClick']);", "onClick", true)]
    [InlineData("handlers[\"onClick\"]();", "onClick", false)]
    [InlineData("register(handlers.onClick as Callback);", "onClick", true)]
    [InlineData("handlers.onClick!();", "onClick", false)]
    public async Task RecognizesStaticallyNamedImportedMembers(string use, string name, bool valueArgument)
    {
        var structure = await AnalyzeAsync("a.ts", SupportedLanguage.TypeScript, "import * as handlers from './handlers'; " + use);

        Assert.Equal(
            [new FileCallReference(name, ModuleSpecifier: "./handlers", IsValueArgument: valueArgument)],
            structure.CallReferences!.Where(reference => reference.ModuleSpecifier is not null));
    }

    [Fact]
    public async Task IgnoresDynamicComputedImportProperties()
    {
        var structure = await AnalyzeAsync("a.js", SupportedLanguage.JavaScript, "import * as handlers from './handlers'; register(handlers[key]);");

        Assert.DoesNotContain(structure.CallReferences!, reference => reference.ModuleSpecifier is not null);
    }

    [Theory]
    [InlineData("<button onClick={onClick} />", "onClick", true)]
    [InlineData("<button onClick={(onClick as Callback)}></button>", "onClick", true)]
    [InlineData("<components.button />", "button", false)]
    public async Task ResolvesImportedJsxValuesWithoutTreatingIntrinsicTagsAsImports(string jsx, string name, bool valueArgument)
    {
        var structure = await AnalyzeAsync(
            "a.tsx", SupportedLanguage.Tsx,
            "import { button, onClick } from './handlers'; import * as components from './handlers'; const view = " + jsx + ";");

        Assert.Equal(
            [new FileCallReference(name, ModuleSpecifier: "./handlers", IsValueArgument: valueArgument)],
            structure.CallReferences);
    }

    [Theory]
    [InlineData("function render(value = run()) { var run = () => {}; run(); }")]
    [InlineData("const render = (value = run()) => { for (var run of callbacks) {} run(); };")]
    public async Task ResolvesDefaultInitializersOutsideTheFunctionBodyVariableScope(string source)
    {
        var structure = await AnalyzeAsync("a.js", SupportedLanguage.JavaScript, "import { run } from './service'; " + source);

        Assert.Equal([new FileCallReference("run", ModuleSpecifier: "./service")], structure.CallReferences);
    }

    [Theory]
    [InlineData("for (const run of callbacks) { run(); }")]
    [InlineData("for (let run in callbacks) { run(); }")]
    [InlineData("for (const { run } of callbacks) { run(); }")]
    [InlineData("function render() { for (var run of callbacks) {} run(); }")]
    public async Task ResolvesImportedCallsOnlyOutsideLoopBindingScope(string loop)
    {
        var structure = await AnalyzeAsync("a.js", SupportedLanguage.JavaScript, "import { run } from './service'; " + loop + " run();");

        Assert.Equal([new FileCallReference("run", ModuleSpecifier: "./service")], structure.CallReferences);
    }

    [Fact]
    public async Task RecordsLiteralBindingsExposedThroughAnExportList()
    {
        var structure = await AnalyzeAsync(
            "a.ts", SupportedLanguage.TypeScript,
            """
            export { version as apiVersion, version as default, run, mutable };
            const version = 42;
            const run = () => version;
            let mutable = 4;
            export { version as aliased } from './different-module';
            """);

        Assert.Equal(["apiVersion", "default"], structure.NonCallableExports.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PropagatesCallerCancellation()
    {
        var cancellation = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AnalyzeAsync(
            "a.py", SupportedLanguage.Python, "import service\nservice.refresh()", cancellation));
    }

    private static Task<FileCallStructure> AnalyzeAsync(string path, SupportedLanguage language, string source, CancellationToken ct = default)
    {
        var analyzer = AnalyzerTestFactory.CreateAnalyzer();
        Assert.True(analyzer.IsAvailable, "These call-analysis tests require the packaged Tree-sitter native runtime.");

        return analyzer.GetFileCallStructureAsync(new StructuralParseRequest(path, language, source, []), ct);
    }
}
