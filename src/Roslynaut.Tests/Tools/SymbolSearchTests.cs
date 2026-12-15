using Microsoft.CodeAnalysis;
using Roslynaut.Tools;

namespace Roslynaut.Tests.Tools;

/// <summary>Every tool that finds symbols by text also accepts names qualified with namespaces and containing types.</summary>
public class SymbolSearchTests
{
    private const string Bar = "Some.Foo.Package.Foo.Bar";
    private const string Barrier = "Some.Foo.Package.Foo.Barrier";
    private const string Baz = "Some.Foo.Package.Foo.Bar.Baz";
    private const string Qux = "Some.Foo.Package.Foo.Bar.Baz().qux";
    private const string OtherBar = "Other.Bar";

    // The last segment matches as a prefix, as with unqualified names.
    [TestCase("Some.Foo.Package.Foo.Bar", new[] { Bar, Barrier })]
    [TestCase("Foo.Bar", new[] { Bar, Barrier })]
    [TestCase("Package.Foo.Bar.Baz", new[] { Baz })]
    [TestCase("Bar", new[] { Bar, Barrier, OtherBar })]
    public async Task WorkspaceSymbols_FindsQualifiedNames(string query, string[] expected)
    {
        var entries = await WorkspaceSymbolsTool.SearchAsync(TestSolution.Nested, query, includeReferenced: false, CancellationToken.None);

        entries.Select(TestSolution.PathOf).Should().BeEquivalentTo(expected);
    }

    // With includeReferenced, the referenced assemblies' types come after the solution's declarations, by substring, humps or qualified name.
    [Test]
    public async Task WorkspaceSymbols_WithReferenced_FindsTheirTypesToo()
    {
        var solution = TestSolution.Create("namespace App { class StringBox { } }");
        async Task<List<string>> SearchAsync(string query) =>
            [.. (await WorkspaceSymbolsTool.SearchAsync(solution, query, includeReferenced: true, CancellationToken.None)).Select(TestSolution.PathOf)];

        (await SearchAsync("StringB")).Should().StartWith("App.StringBox").And.Contain("System.Text.StringBuilder");
        (await SearchAsync("SB")).Should().Contain("System.Text.StringBuilder");
        (await SearchAsync("Generic.List")).Should().Contain("System.Collections.Generic.List").And.NotContain(path => !path.StartsWith("System.Collections.Generic."));
        (await WorkspaceSymbolsTool.SearchAsync(solution, "StringB", includeReferenced: false, CancellationToken.None)).Select(TestSolution.PathOf).Should().Equal("App.StringBox");
    }

    // Used by list_symbols, and by find_symbols for its scope.
    [TestCase("Some.Foo.Package.Foo.Bar", Bar)]
    [TestCase("Package.Foo.Bar", Bar)]
    [TestCase("Some.Foo.Package.Foo.Bar.Baz.qux", Qux)]
    public async Task ResolveSymbolPath_FindsQualifiedNames(string path, string expected)
    {
        var symbols = await SymbolTree.ResolveAsync(TestSolution.Nested, path, CancellationToken.None);

        symbols.Select(symbol => TestSolution.PathOf(SymbolEntry.From(symbol))).Should().ContainSingle().Which.Should().Be(expected);
    }

    // A project's namespace also holds what the projects it references declare there. When its references are not theirs, as for a project of
    // another framework, those are copies of the referenced projects' symbols; references of their own to the same file make that happen too.
    [Test]
    public async Task ResolveSymbolPath_ThroughANamespaceOfSeveralProjects_FindsEachSymbolOnce()
    {
        var lib = TestSolution.Create("namespace Shapes { public class Circle { } } namespace Shapes.Internal { class Registry { } }").Projects.Single();
        var solution = lib.Solution.AddProject("App", "App", LanguageNames.CSharp)
            .WithCompilationOptions(lib.CompilationOptions!)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddProjectReference(new ProjectReference(lib.Id))
            .AddDocument("App.cs", "namespace Shapes.App { class Program { } }").Project.Solution;

        (await SymbolTree.ResolveAsync(solution, "Shapes.Circle", CancellationToken.None)).Should().ContainSingle();
        var children = new List<SymbolEntry>();
        foreach (var shapes in await SymbolTree.ResolveAsync(solution, "Shapes", CancellationToken.None))
            children.AddRange((await SymbolTree.GetChildrenAsync(solution, shapes, CancellationToken.None)).Select(child => SymbolEntry.From(child)));
        children.Distinct().Select(TestSolution.PathOf).Should().BeEquivalentTo("Shapes.Circle", "Shapes.Internal", "Shapes.App");
    }

    // A path that names nothing in source names the referenced assemblies' types and members, qualified as far as wanted, with generics as
    // code writes them, without their type parameters' names, or by metadata name.
    [TestCase("System.Collections.Generic.List<T>", "T:System.Collections.Generic.List`1")]
    [TestCase("Generic.List<T>", "T:System.Collections.Generic.List`1")]
    [TestCase("list<int>", "T:System.Collections.Generic.List`1")]
    [TestCase("List<>", "T:System.Collections.Generic.List`1")]
    [TestCase("System.Collections.Generic.List`1", "T:System.Collections.Generic.List`1")]
    [TestCase("Dictionary<,>", "T:System.Collections.Generic.Dictionary`2")]
    [TestCase("Dictionary<TKey, TValue>.TryGetValue", "M:System.Collections.Generic.Dictionary`2.TryGetValue(`0,`1@)")]
    [TestCase("Dictionary`2.KeyCollection", "T:System.Collections.Generic.Dictionary`2.KeyCollection")]
    [TestCase("System.Math.Max(int, int)", "M:System.Math.Max(System.Int32,System.Int32)")]
    [TestCase("Enumerable.Select``2(IEnumerable<TSource>, Func<TSource, TResult>)", "M:System.Linq.Enumerable.Select``2(System.Collections.Generic.IEnumerable{``0},System.Func{``0,``1})")]
    [TestCase("List<T>..ctor()", "M:System.Collections.Generic.List`1.#ctor")]
    public async Task ResolveSymbolPath_FindsReferencedAssemblySymbols(string path, string id)
    {
        var solution = TestSolution.Create("class C { }").Projects.Single()
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location)).Solution;

        (await SymbolTree.ResolveAsync(solution, path, CancellationToken.None)).Select(symbol => symbol.GetDocumentationCommentId()).Should().Equal(id);
    }

    [Test]
    public async Task ResolveSymbolPath_OfAGenericTypeInSource_TakesItsArity()
    {
        var solution = TestSolution.Create("namespace Boxes { class Box<T> { void Put<U>(U item) { } } class Box { } }");

        (await SymbolTree.ResolveAsync(solution, "Box`1", CancellationToken.None)).Should().ContainSingle().Which.Should().BeAssignableTo<INamedTypeSymbol>().Which.Arity.Should().Be(1);
        (await SymbolTree.ResolveAsync(solution, "Box<>.Put``1", CancellationToken.None)).Should().ContainSingle().Which.Name.Should().Be("Put");
    }

    // The source's declarations come first: a type of its own hides a referenced one of the same name.
    [Test]
    public async Task ResolveSymbolPath_PrefersTheSourceToReferencedAssemblies()
    {
        var solution = TestSolution.Create("namespace App { class Math { public static int Max(int a, int b) => a; } }");

        (await SymbolTree.ResolveAsync(solution, "Math.Max", CancellationToken.None)).Should().ContainSingle().Which.Locations.Should().OnlyContain(location => location.IsInSource);
        (await SymbolTree.ResolveAsync(solution, "System.Math.Max(int, int)", CancellationToken.None)).Should().ContainSingle().Which.Locations.Should().OnlyContain(location => location.IsInMetadata);
    }

    // Projects that reference the same assembly each have a symbol of it.
    [Test]
    public async Task ResolveSymbolPath_OfAnAssemblyThatProjectsShare_FindsEachSymbolOnce()
    {
        var lib = TestSolution.Create("namespace Lib { public class A { } }").Projects.Single();
        var solution = lib.Solution.AddProject("App", "App", LanguageNames.CSharp)
            .WithCompilationOptions(lib.CompilationOptions!.WithMetadataImportOptions(MetadataImportOptions.All))
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument("App.cs", "namespace App { class B { } }").Project.Solution;

        (await SymbolTree.ResolveAsync(solution, "System.String.Format(string, object)", CancellationToken.None)).Should().ContainSingle();
    }

    // Top-level statements compile into Program.<Main>$, as results name them; their locals are its own, not those of the types beside them.
    [Test]
    public async Task ResolveSymbolPath_ReachesTopLevelStatements()
    {
        var solution = TestSolution.Create("var count = 1;\nSystem.Console.WriteLine(Twice(count));\n\nstatic int Twice(int x) => x * 2;\n\nclass Helper { int size; }\n")
            .Projects.Single().WithCompilationOptions(new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.ConsoleApplication)).Solution;
        async Task<ISymbol> ResolveAsync(string path) => (await SymbolTree.ResolveAsync(solution, path, CancellationToken.None)).Single();

        var entryPoint = await ResolveAsync("Program.<Main>$");

        (await ResolveAsync("program")).Should().Be(entryPoint.ContainingType);
        entryPoint.Name.Should().Be("<Main>$");
        (await ResolveAsync("Program.<Main>$.count")).Should().BeAssignableTo<ILocalSymbol>();
        (await ResolveAsync("Program.<Main>$.Twice.x")).Should().BeAssignableTo<IParameterSymbol>();
        (await SymbolTree.GetChildrenAsync(solution, entryPoint, CancellationToken.None)).Select(symbol => symbol.Name).Should().Equal("count", "Twice", "x");
    }

    [TestCase("Some.Foo.Package.Foo.Bar", new[] { Bar, Barrier })]
    [TestCase("Some.Foo.Package.Foo.Bar$", new[] { Bar })]
    [TestCase(@"Foo\.Bar", new[] { Bar, Barrier })]
    [TestCase("Other.Bar|Foo.Bar$", new[] { OtherBar, Bar })]
    [TestCase("Foo.Bar.Baz.qux", new[] { Qux })]
    [TestCase(@"Package\.Foo", new[] { "Some.Foo.Package.Foo" }, TestName = "FindSymbols_QualifiedName_DoesNotMatchDescendants")]
    [TestCase("^Bar$", new[] { Bar, OtherBar }, TestName = "FindSymbols_UnqualifiedName_MatchesNameOnly")]
    [TestCase("^Ba.*z$", new[] { Baz }, TestName = "FindSymbols_WildcardWithoutQualifier_MatchesNameOnly")]
    public async Task FindSymbols_FindsQualifiedNames(string query, string[] expected)
    {
        (await FindSymbolsAsync(query)).Should().BeEquivalentTo(expected);
    }

    [Test]
    public async Task FindSymbols_FindsQualifiedNamespace()
    {
        (await FindSymbolsAsync("Some.Foo.Package$", kind: SymbolCategory.Namespace)).Should().ContainSingle().Which.Should().Be("Some.Foo.Package");
    }

    [Test]
    public async Task FindSymbols_FindsQualifiedNameWithinScope()
    {
        (await FindSymbolsAsync("Bar.Baz", scope: "Some.Foo.Package.Foo")).Should().ContainSingle().Which.Should().Be(Baz);
    }

    private static async Task<IEnumerable<string>> FindSymbolsAsync(string query, string? scope = null, SymbolCategory kind = SymbolCategory.Any)
    {
        var entries = await FindSymbolsTool.SearchAsync(TestSolution.Nested, FindSymbolsTool.ParseQuery(query), scope, kind, CancellationToken.None);
        return entries.Select(TestSolution.PathOf);
    }
}
