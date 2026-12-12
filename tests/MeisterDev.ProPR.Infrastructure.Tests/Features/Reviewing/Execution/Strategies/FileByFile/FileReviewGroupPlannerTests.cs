// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Tests.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

public sealed class FileReviewGroupPlannerTests
{
    [Fact]
    public async Task ConnectsAnExplicitBaseCallToTheChangedBaseDespiteTheOverrideName()
    {
        var planner = new FileReviewGroupPlanner(FileByFileContextPrefetchStageTests.CreateRoslynAnalyzer());
        var baseFile = File("Base.cs") with { FullContent = "class Base { public virtual void Update() {} }" };
        var childFile = File("Child.cs") with { FullContent = "class Child : Base { public override void Update() => base.Update(); }" };
        var otherFile = File("Other.cs") with { FullContent = "class Other { public void Update() {} }" };

        var groups = await PlanAsync(planner, 3, baseFile, childFile, otherFile);

        Assert.Equal(["Base.cs,Child.cs", "Other.cs"], Paths(groups));
    }

    [Theory]
    [InlineData("Unrelated.Refresh()", false)]
    [InlineData("Service.Refresh()", true)]
    [InlineData("service.Refresh()", true)]
    public async Task UsesTheQualifiedCallReceiverWhenMatchingCSharpMethods(string invocation, bool coupled)
    {
        var planner = new FileReviewGroupPlanner(FileByFileContextPrefetchStageTests.CreateRoslynAnalyzer());
        var caller = File("Caller.cs") with { FullContent = $"class Caller {{ void Run(Service service) => {invocation}; }}" };
        var service = File("Service.cs") with { FullContent = "class Service { public void Refresh() {} }" };

        var groups = await PlanAsync(planner, 2, caller, service);

        Assert.Equal(coupled ? ["Caller.cs,Service.cs"] : new[] { "Caller.cs", "Service.cs" }, Paths(groups));
    }

    [Theory]
    [InlineData("Service service = new(); void Run(Other service) => this.service.Refresh();")]
    [InlineData("void Run(Service service) => service.Refresh(); void OtherMethod(Other service) {}")]
    [InlineData("void Run() { { Service service = new(); service.Refresh(); } { Other service = new(); } }")]
    public async Task CSharpReceiverIsResolvedInItsOwnScope(string body)
    {
        var planner = new FileReviewGroupPlanner(FileByFileContextPrefetchStageTests.CreateRoslynAnalyzer());
        var caller = File("Caller.cs") with { FullContent = $"class Caller {{ {body} }}" };
        var service = File("Service.cs") with { FullContent = "class Service { public void Refresh() {} }" };

        var groups = await PlanAsync(planner, 2, caller, service);

        Assert.Equal(["Caller.cs,Service.cs"], Paths(groups));
    }

    [Theory]
    [InlineData(
        "using Library; class Caller { void Run() => Outer.Service.Refresh(); }",
        "namespace Library; class Outer { public class Service { public static void Refresh() {} } }")]
    [InlineData(
        "using ServiceAlias = Library.Outer.Service; class Caller { void Run() => ServiceAlias.Refresh(); }",
        "namespace Library; class Outer { public class Service { public static void Refresh() {} } }")]
    [InlineData(
        "class Caller { void Run(Service service) => service.Refresh(); }",
        "static class ServiceExtensions { public static void Refresh(this Service service) {} }")]
    public async Task FindsChangedNestedTypeAndExtensionMethodOwners(string callerSource, string serviceSource)
    {
        var planner = new FileReviewGroupPlanner(FileByFileContextPrefetchStageTests.CreateRoslynAnalyzer());
        var caller = File("Caller.cs") with { FullContent = callerSource };
        var service = File("Service.cs") with { FullContent = serviceSource };

        var groups = await PlanAsync(planner, 2, caller, service);

        Assert.Equal(["Caller.cs,Service.cs"], Paths(groups));
    }

    [SkippableTheory]
    [InlineData("const view = <LocalComponent />;")]
    [InlineData("register(LocalComponent);")]
    public async Task ConnectsAnImportedComponentUsedInJsxOrPassedToAnotherFunction(string use)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("src/tests/Test.tsx") with
        {
            FullContent = "import LocalComponent from '../Component';\n" + use,
        };
        var component = File("src/Component.tsx") with { FullContent = "export default function Component() { return <div/>; }" };
        var sameName = File("other/Component.tsx") with { FullContent = component.FullContent };

        var groups = await PlanAsync(planner, 3, caller, component, sameName);

        Assert.Equal(["other/Component.tsx", "src/Component.tsx,src/tests/Test.tsx"], Paths(groups));
    }

    [SkippableFact]
    public async Task DoesNotMatchAQualifiedJavaScriptReceiverToAnUnrelatedMethod()
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("Caller.ts") with { FullContent = "ExternalService.refresh();" };
        var service = File("Service.ts") with { FullContent = "export class Service { static refresh() {} }" };

        var groups = await PlanAsync(planner, 2, caller, service);

        Assert.Equal(["Caller.ts", "Service.ts"], Paths(groups));
    }

    [SkippableTheory]
    [InlineData("function render(LocalComponent: any) { return <LocalComponent />; }", false)]
    [InlineData("function render() { const LocalComponent = () => null; return <LocalComponent />; }", false)]
    [InlineData("function render(LocalComponent: any) { return <LocalComponent />; }\nregister(LocalComponent);", true)]
    public async Task JavaScriptUsesResolveToTheImportOnlyOutsideShadowingScopes(string use, bool coupled)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("Caller.tsx") with { FullContent = "import LocalComponent from './Component';\n" + use };
        var component = File("Component.tsx") with { FullContent = "export default function Component() { return <div/>; }" };

        var groups = await PlanAsync(planner, 2, caller, component);

        Assert.Equal(coupled ? ["Caller.tsx,Component.tsx"] : new[] { "Caller.tsx", "Component.tsx" }, Paths(groups));
    }

    [SkippableTheory]
    [InlineData("import { version } from './Library'; log(version);", "export const version = 42;")]
    [InlineData("import { version as value } from './Library'; log(value);", "export const version = 42;")]
    [InlineData("import * as library from './Library'; log(library.version);", "export const version = 42;")]
    [InlineData("import { version } from './Library'; log(version);", "const value = 42; export { value as version };")]
    public async Task PassingKnownImportedDataDoesNotCreateACallEdge(string callerSource, string export)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("Caller.ts") with { FullContent = callerSource };
        var library = File("Library.ts") with { FullContent = export + " export function unrelated() {}" };

        var groups = await PlanAsync(planner, 2, caller, library);

        Assert.Equal(["Caller.ts", "Library.ts"], Paths(groups));
    }

    [SkippableTheory]
    [InlineData(".py", "def run():\n    other.refresh()", "def refresh():\n    pass", false)]
    [InlineData(".py", "def run():\n    refresh()", "def refresh():\n    pass", true)]
    [InlineData(".py", "def run():\n    (refresh)()", "def refresh():\n    pass", true)]
    [InlineData(".py", "def run(refresh):\n    refresh()", "def refresh():\n    pass", false)]
    [InlineData(".java", "class Caller { void run() { Other.refresh(); } }", "class Service { static void refresh() {} }", false)]
    [InlineData(".java", "class Caller extends Service { void run() { refresh(); } }", "class Service { void refresh() {} }", true)]
    [InlineData(".java", "class Caller { void run() { new Service<Integer>(); } }", "class Service<T> {}", true)]
    public async Task TreeSitterDoesNotInferExplicitUnresolvedReceiversFromBareNames(string extension, string callerSource, string serviceSource, bool coupled)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("Caller" + extension) with { FullContent = callerSource };
        var service = File("Service" + extension) with { FullContent = serviceSource };

        var groups = await PlanAsync(planner, 2, caller, service);

        Assert.Equal(coupled ? [$"{caller.Path},{service.Path}"] : new[] { caller.Path, service.Path }, Paths(groups));
    }

    [SkippableTheory]
    [InlineData("caller.py", "import service\nservice.refresh()", "service.py")]
    [InlineData("caller.py", "import pkg.service\npkg.service.refresh()", "pkg/service.py")]
    [InlineData("pkg/caller.py", "from . import service\nservice.refresh()", "pkg/service.py")]
    [InlineData("pkg/tools/caller.py", "from ..service import refresh as update\nupdate()", "pkg/service.py")]
    [InlineData("src/pkg/caller.py", "from pkg import service\nservice.refresh()", "src/pkg/service/__init__.py")]
    public async Task ConnectsPythonCallsToTheImportedModule(string callerPath, string source, string servicePath)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File(callerPath) with { FullContent = source };
        var service = File(servicePath) with { FullContent = "def refresh():\n    pass" };
        var unrelated = File("unrelated/service.py") with { FullContent = service.FullContent };

        var groups = await PlanAsync(planner, 3, caller, service, unrelated);

        Assert.Equal([string.Join(',', new[] { callerPath, servicePath }.Order(StringComparer.Ordinal)), "unrelated/service.py"], Paths(groups));
    }

    [SkippableFact]
    public async Task UnknownPythonModuleDoesNotFallBackToABareName()
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("caller.py") with { FullContent = "from unrelated import refresh\nrefresh()" };
        var service = File("service.py") with { FullContent = "def refresh():\n    pass" };

        Assert.Equal(["caller.py", "service.py"], Paths(await PlanAsync(planner, 2, caller, service)));
    }

    [SkippableTheory]
    [InlineData("Caller.ts", "./service.js", "service.ts", null)]
    [InlineData("Caller.tsx", "./service.jsx", "service.tsx", "service.jsx")]
    [InlineData("Caller.ts", "./service.js", "service.ts", "service.js")]
    [InlineData("Caller.ts", "./service.js", "service.d.ts", "service.js")]
    [InlineData("Caller.ts", "./service.js", "service.js", null)]
    [InlineData("Caller.js", "./service.js", "service.js", "service.ts")]
    public async Task ResolvesTheImportAccordingToTheCallerLanguage(string callerPath, string specifier, string match, string? other)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File(callerPath) with { FullContent = $"import {{ run }} from '{specifier}'; run();" };
        var target = File(match) with { FullContent = "export function run() {}" };
        var files = other is null ? new[] { caller, target } : [caller, target, File(other) with { FullContent = target.FullContent }];

        var groups = await PlanAsync(planner, 3, files);

        Assert.Equal(other is null ? [$"{callerPath},{match}"] : new[] { $"{callerPath},{match}", other }, Paths(groups));
    }

    [SkippableTheory]
    [InlineData("import service\nservice.Service.refresh()")]
    [InlineData("from service import Service\nService.refresh()")]
    public async Task LinksAnImportedPythonClassCallToTheChangedSourceModule(string source)
    {
        var planner = PlannerWithTreeSitter();
        var caller = File("caller.py") with { FullContent = source };
        var service = File("service.py") with { FullContent = "class Service:\n    def refresh():\n        pass" };
        var unrelated = File("unrelated.py") with { FullContent = service.FullContent };

        Assert.Equal(["caller.py,service.py", "unrelated.py"], Paths(await PlanAsync(planner, 3, caller, service, unrelated)));
    }

    [Fact]
    public async Task JoinsTransitiveCallsInBothDirectionsAndKeepsUnrelatedFilesSeparate()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B"]),
            ("b.cs", ["B"], ["A", "External"]),
            ("c.cs", ["C"], ["B"]),
            ("d.cs", ["D"], ["External", "D"]));

        var groups = await PlanAsync(planner, 3, File("d.cs"), File("c.cs"), File("a.cs"), File("b.cs"));

        Assert.Equal(["a.cs,b.cs,c.cs", "d.cs"], Paths(groups));
        Assert.Equal([3, 1], groups.Select(group => group.EstimatedDiffTokens));
    }

    [Fact]
    public async Task UsesCallsInBothDirectionsToResolveCompetitionForTheLastSlot()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B", "B", "C"]),
            ("b.cs", ["B"], []),
            ("c.cs", ["C"], ["A", "A"]));

        var groups = await PlanAsync(planner, 2, File("a.cs"), File("b.cs"), File("c.cs"));

        Assert.Equal(["a.cs,c.cs", "b.cs"], Paths(groups));
    }

    [Fact]
    public async Task CountsRepeatedCallsToTheSameDestination()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B", "C", "C"]),
            ("b.cs", ["B"], []),
            ("c.cs", ["C"], []));

        var groups = await PlanAsync(planner, 2, File("a.cs"), File("b.cs"), File("c.cs"));

        Assert.Equal(["a.cs,c.cs", "b.cs"], Paths(groups));
    }

    [Fact]
    public async Task TiesAndGroupMembersAreOrderedByOrdinalPath()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B", "C"]),
            ("b.cs", ["B"], []),
            ("c.cs", ["C"], []));
        var files = new[] { File("c.cs"), File("a.cs"), File("b.cs") };

        var first = await PlanAsync(planner, 2, files);
        var second = await PlanAsync(planner, 2, files.Reverse().ToArray());

        Assert.Equal(["a.cs,b.cs", "c.cs"], Paths(first));
        Assert.Equal(Paths(first), Paths(second));
    }

    [Fact]
    public async Task CanFitAConnectionAfterRejectingTheStrongestOverBudgetEdge()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B", "B", "C"]),
            ("b.cs", ["B"], ["A"]),
            ("c.cs", ["C"], []));
        var files = new[] { File("a.cs", tokens: 4), File("b.cs", tokens: 4), File("c.cs", tokens: 2) };

        var groups = await PlanAsync(planner, 6, files);

        Assert.Equal(["a.cs,c.cs", "b.cs"], Paths(groups));
        Assert.Equal([6, 4], groups.Select(group => group.EstimatedDiffTokens));
    }

    [Fact]
    public async Task SplitsOversizedComponentsAndRetainsAllStandaloneFiles()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B"]),
            ("b.cs", ["B"], ["C"]),
            ("c.cs", ["C"], ["D"]),
            ("d.cs", ["D"], ["E"]),
            ("e.cs", ["E"], ["A"]));
        var files = new[] { File("a.cs", 5), File("b.cs", 4), File("c.cs", 3), File("d.cs", 3), File("e.cs", 10) };

        var groups = await PlanAsync(planner, 7, files);

        Assert.Equal(["a.cs", "b.cs,c.cs", "d.cs", "e.cs"], Paths(groups));
        Assert.Equal([5, 7, 3, 10], groups.Select(group => group.EstimatedDiffTokens));
    }

    [Fact]
    public async Task IgnoresAmbiguousDefinitionsLocalRecursionAndUndeclaredCalls()
    {
        var planner = Planner(
            ("a.cs", ["Local", "Shared"], ["Local", "Shared", "Missing"]),
            ("b.cs", ["Shared"], []),
            ("c.cs", [], ["Shared", "Local"]));

        var groups = await PlanAsync(planner, 3, File("a.cs"), File("b.cs"), File("c.cs"));

        Assert.Equal(["a.cs,c.cs", "b.cs"], Paths(groups));
    }

    [Fact]
    public async Task MultipleDeclarationsOfTheSameNameInOneFileStillIdentifyItsOwner()
    {
        var planner = Planner(("a.cs", ["Target", "Target"], []), ("b.cs", [], ["Target"]));

        Assert.Equal(["a.cs,b.cs"], Paths(await PlanAsync(planner, 2, File("a.cs"), File("b.cs"))));
    }

    [Fact]
    public async Task NamesDoNotCoupleDifferentLanguagesButJavaScriptCanCallTypeScript()
    {
        var planner = Planner(
            ("a.ts", ["Build"], ["PythonOnly"]),
            ("b.js", [], ["Build"]),
            ("c.tsx", [], ["Build"]),
            ("d.py", ["Build", "PythonOnly"], []));

        var groups = await PlanAsync(planner, 4, File("a.ts"), File("b.js"), File("c.tsx"), File("d.py"));

        Assert.Equal(["a.ts,b.js,c.tsx", "d.py"], Paths(groups));
    }

    [Fact]
    public async Task LeavesBinaryDeletedUnsupportedAndIncompleteFilesAsSingletons()
    {
        var planner = Planner(
            ("a.cs", ["Target"], ["MissingSource", "MissingDiff", "Binary", "Deleted", "Doc"]),
            ("b.cs", ["Binary"], ["Target"]),
            ("c.cs", ["Deleted"], ["Target"]),
            ("d.cs", ["MissingSource"], ["Target"]),
            ("e.cs", ["MissingDiff"], ["Target"]),
            ("f.txt", ["Doc"], ["Target"]));

        var groups = await PlanAsync(
            planner, 9, File("a.cs"), File("b.cs") with { IsBinary = true },
            File("c.cs") with { ChangeType = ChangeType.Delete },
            File("d.cs") with { FullContent = "" }, File("e.cs") with { UnifiedDiff = "" }, File("f.txt"));

        Assert.Equal(["a.cs", "b.cs", "c.cs", "d.cs", "e.cs", "f.txt"], Paths(groups));
    }

    [Fact]
    public async Task UnavailableStructureAndEmptyInputsPreserveCoverage()
    {
        var planner = new FileReviewGroupPlanner(null);
        Assert.Empty(await PlanAsync(planner, 2));
        Assert.Equal(["a.cs"], Paths(await PlanAsync(planner, 2, File("a.cs"))));
        Assert.Equal(["a.cs", "b.cs"], Paths(await PlanAsync(planner, 2, File("b.cs"), File("a.cs"))));
    }

    [Fact]
    public async Task GroupMembershipKeepsCaseDistinctPathsAndCountsEachPathOnce()
    {
        var planner = Planner(("a.cs", ["A"], ["B"]), ("A.cs", ["B"], ["A"]));
        var a = File("a.cs");

        Assert.Equal(["A.cs,a.cs"], Paths(await PlanAsync(planner, 2, a, File("A.cs"), a)));
    }

    [Fact]
    public async Task TokenTotalCannotOverflowIntoAFittingGroup()
    {
        var planner = Planner(("a.cs", ["A"], ["B"]), ("b.cs", ["B"], []));

        var groups = await planner.PlanAsync([File("a.cs"), File("b.cs")], int.MaxValue, _ => int.MaxValue, CancellationToken.None);

        Assert.Equal(["a.cs", "b.cs"], Paths(groups));
    }

    [Fact]
    public async Task NonPositiveGroupBudgetLeavesAllFilesAsSingletons()
    {
        var planner = Planner(("a.cs", ["A"], ["B"]), ("b.cs", ["B"], []));

        Assert.Equal(["a.cs", "b.cs"], Paths(await PlanAsync(planner, 0, File("a.cs"), File("b.cs"))));
    }

    [Fact]
    public async Task ExactPromptCheckKeepsASmallerCoupledGroup()
    {
        var planner = Planner(
            ("a.cs", ["A"], ["B", "B", "C"]),
            ("b.cs", ["B"], ["C"]),
            ("c.cs", ["C"], []));

        var groups = await planner.PlanAsync(
            [File("a.cs"), File("b.cs"), File("c.cs")], 3, _ => 1, CancellationToken.None,
            group => group.Count <= 2);

        Assert.Equal(["a.cs,b.cs", "c.cs"], Paths(groups));
    }

    [Fact]
    public async Task StructuralLimitUsesUtf8BytesBeforeParsing()
    {
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer.GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns(new FileCallStructure(["Target"], ["Target"]));
        var planner = new FileReviewGroupPlanner(analyzer, maxStructuralParseBytes: 6);

        var groups = await PlanAsync(planner, 3, File("a.cs"), File("b.cs") with { FullContent = "öööö" });

        Assert.Equal(["a.cs", "b.cs"], Paths(groups));
        await analyzer.Received(1).GetFileCallStructureAsync(Arg.Is<StructuralParseRequest>(file => file.Path == "a.cs"), Arg.Any<CancellationToken>());
        await analyzer.DidNotReceive().GetFileCallStructureAsync(Arg.Is<StructuralParseRequest>(file => file.Path == "b.cs"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        using var source = new CancellationTokenSource();
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer.GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), source.Token).Returns(_ =>
        {
            source.Cancel();
            return FileCallStructure.Empty;
        });
        var planner = new FileReviewGroupPlanner(analyzer);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planner.PlanAsync([File("a.cs"), File("b.cs")], 10, _ => 1, source.Token));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task StopsPlanningBeforeAnalyzingAnyMoreFiles(bool stoppedAtStart, int expectedParses)
    {
        var stopped = stoppedAtStart;
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer.GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stopped = true;
            return FileCallStructure.Empty;
        });
        var planner = new FileReviewGroupPlanner(analyzer);

        var groups = await planner.PlanAsync([File("a.cs"), File("b.cs")], 10, _ => 1, CancellationToken.None, shouldStop: () => stopped);

        Assert.Empty(groups);
        await analyzer.Received(expectedParses).GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>());
    }

    [SkippableTheory]
    [InlineData("import \"example.org/acme/internal/service\"", "func run() { service.Refresh() }", true)]
    [InlineData("import svc \"example.org/acme/internal/service\"", "func run() { svc.Refresh() }", true)]
    [InlineData("import svc \"../../internal/service\"", "func run() { svc.Refresh() }", true)]
    [InlineData("import svc \"example.org/acme/internal/service\"", "func run(svc LocalService) { svc.Refresh() }", false)]
    [InlineData("import svc \"example.org/acme/internal/service\"", "func run() { svc := LocalService{}; svc.Refresh() }", false)]
    [InlineData("import svc \"example.org/other/service\"", "func run() { svc.Refresh() }", false)]
    public async Task GoCallsMatchTheImportedPackageOnlyWhenTheReceiverResolves(string import, string body, bool coupled)
    {
        var caller = File("cmd/app/caller.go") with { FullContent = $"package app\n{import}\n{body}" };
        var service = File("internal/service/service.go") with { FullContent = "package service\nfunc Refresh() {}" };

        var groups = await PlanAsync(PlannerWithTreeSitter(), 2, caller, service);

        Assert.Equal(coupled ? ["cmd/app/caller.go,internal/service/service.go"] : new[] { caller.Path, service.Path }, Paths(groups));
    }

    [SkippableTheory]
    [InlineData("app/helper.go", "app", true)]
    [InlineData("app/helper.go", "app_test", false)]
    [InlineData("other/helper.go", "other", false)]
    [InlineData("other/helper.go", "app", false)]
    public async Task GoBareCallsAreScopedByPackageAndDirectory(string helperPath, string helperPackage, bool coupled)
    {
        var caller = File("app/caller.go") with { FullContent = "package app\nfunc run() { helper() }" };
        var helper = File(helperPath) with { FullContent = $"package {helperPackage}\nfunc helper() {{}}" };

        var groups = await PlanAsync(PlannerWithTreeSitter(), 2, caller, helper);

        Assert.Equal(coupled ? ["app/caller.go,app/helper.go"] : new[] { caller.Path, helper.Path }, Paths(groups));
    }

    [SkippableTheory]
    [InlineData("package example; class Caller { void run() { Service.refresh(); } }", true)]
    [InlineData("package client; import example.Service; class Caller { void run() { Service.refresh(); } }", true)]
    [InlineData("package client; class Caller { void run() { example.Service.refresh(); } }", true)]
    [InlineData("package client; class Caller { void run() { Service.refresh(); } }", false)]
    [InlineData("package example; class Caller { void run(LocalService Service) { Service.refresh(); } }", false)]
    [InlineData("package example; class Caller { void run() { LocalService Service = new LocalService(); Service.refresh(); } }", false)]
    [InlineData("package example; class Caller { void run() { Service.refresh(); } LocalService Service; }", false)]
    public async Task JavaStaticCallsMatchTheirDeclaringClass(string source, bool coupled)
    {
        var caller = File("Caller.java") with { FullContent = source };
        var service = File("Service.java") with { FullContent = "package example; class Service { static void refresh() {} }" };

        var groups = await PlanAsync(PlannerWithTreeSitter(), 2, caller, service);

        Assert.Equal(coupled ? ["Caller.java,Service.java"] : new[] { caller.Path, service.Path }, Paths(groups));
    }

    private static FileReviewGroupPlanner Planner(params (string Path, string[] Definitions, string[] Calls)[] files)
    {
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        foreach (var (path, definitions, calls) in files)
        {
            analyzer.GetFileCallStructureAsync(Arg.Is<StructuralParseRequest>(request => request.Path == path), Arg.Any<CancellationToken>())
                .Returns(new FileCallStructure(definitions, calls));
        }

        return new FileReviewGroupPlanner(analyzer);
    }

    private static FileReviewGroupPlanner PlannerWithTreeSitter()
    {
        var analyzer = FileByFileContextPrefetchStageTests.CreateRealAnalyzerIfAvailable();
        Skip.If(analyzer is null, "The Tree-sitter native runtime is unavailable.");
        return new FileReviewGroupPlanner(analyzer);
    }

    private static Task<IReadOnlyList<FileReviewGroup>> PlanAsync(FileReviewGroupPlanner planner, int limit, params ChangedFile[] files)
    {
        return planner.PlanAsync(files, limit, file => file.UnifiedDiff.Length, CancellationToken.None);
    }

    private static string[] Paths(IReadOnlyList<FileReviewGroup> groups)
    {
        return groups.Select(group => string.Join(',', group.Files.Select(file => file.Path))).ToArray();
    }

    private static ChangedFile File(string path, int tokens = 1) =>
        new(path, ChangeType.Edit, "source", new string('+', tokens));
}
