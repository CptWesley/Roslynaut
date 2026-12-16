using Microsoft.CodeAnalysis;

namespace Roslynaut.Tests;

[NonParallelizable]
public class WorkspaceServiceTests
{
    // Real builds, loaded through Buildalyzer: it builds a project with TargetFrameworks as the outer build, which has no Compile target,
    // keeps few compiler options, and references projects that only serve as analyzers.
    [Test]
    public async Task Load_ImportedTargetFrameworks_TakesTheCompilerCommandLine()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-load-");
        try
        {
            void Write(string path, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory.FullName, path))!);
                File.WriteAllText(Path.Combine(directory.FullName, path), text);
            }

            Write("Directory.Build.props", """
                <Project>
                  <PropertyGroup><TargetFrameworks>net10.0</TargetFrameworks><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>
                </Project>
                """);
            Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
            Write("Generator/Hidden.cs", "public class Hidden { }");
            Write("App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><ProjectReference Include="../Generator/Generator.csproj" ReferenceOutputAssembly="false" /></ItemGroup>
                </Project>
                """);
            Write("App/Pointer.cs", "public unsafe class Pointer { public int* Address; }");

            var solution = (await new WorkspaceService().GetAsync(Path.Combine(directory.FullName, "App", "App.csproj"))).Solution;
            var app = solution.Projects.Single(project => project.Name == "App");
            var compilation = (await app.GetCompilationAsync())!;

            app.Documents.Select(document => document.Name).Should().Contain("Pointer.cs");
            app.ProjectReferences.Should().BeEmpty();
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // With a reference of its own to each file, every project would load the framework once more, and Roslyn would give App copies of Lib's
    // symbols, as it does for a referenced project whose references differ.
    [Test]
    public async Task Load_ProjectsShareTheReferencesToAFile()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-shared-");
        try
        {
            void Write(string path, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory.FullName, path))!);
                File.WriteAllText(Path.Combine(directory.FullName, path), text);
            }

            Write("Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            Write("Lib/Circle.cs", "namespace Lib; public class Circle { }");
            Write("App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
                </Project>
                """);
            Write("App/Uses.cs", "public static class Uses { public static Lib.Circle Make() => new(); }");

            var solution = (await new WorkspaceService().GetAsync(Path.Combine(directory.FullName, "App", "App.csproj"))).Solution;
            var (lib, app) = (solution.Projects.Single(project => project.Name == "Lib"), solution.Projects.Single(project => project.Name == "App"));
            var (libCompilation, appCompilation) = ((await lib.GetCompilationAsync())!, (await app.GetCompilationAsync())!);

            var runtime = lib.MetadataReferences.OfType<PortableExecutableReference>().Single(reference => Path.GetFileName(reference.FilePath) == "System.Runtime.dll");
            app.MetadataReferences.Should().Contain(runtime);
            appCompilation.GetTypeByMetadataName("Lib.Circle")!.ContainingAssembly.Should().BeSameAs(libCompilation.Assembly);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

[NonParallelizable]
public class OtherFrameworkTests
{
    private DirectoryInfo _directory = null!;
    private Solution _solution = null!;

    // Lib loads for net10.0, its first framework, while Old compiles against its output for netstandard2.0, which has other code.
    [OneTimeSetUp]
    public async Task Load()
    {
        _directory = Directory.CreateTempSubdirectory("roslynaut-frameworks-");
        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_directory.FullName, path))!);
            File.WriteAllText(Path.Combine(_directory.FullName, path), text);
        }

        Write("Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup></Project>""");
        Write("Lib/Guard.cs", """
            public static class Guard
            {
                public static string NotNull(string value) => value;
            #if NET
                public static int Modern() => 1;
            #else
                public static int Legacy() => 1;
            #endif
            }
            """);
        Write("Lib/Extra.cs", "public static class Extra { public static int Value => 1; }");
        Write("Old/Old.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write("Old/Uses.cs", "public static class Uses { public static string Run(string value) => Guard.NotNull(value) + Guard.Legacy() + Extra.Value; }");
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /><ProjectReference Include="../Old/Old.csproj" /></ItemGroup>
            </Project>
            """);
        Write("App/Program.cs", "public static class Program { public static string Run() => Uses.Run(Guard.NotNull(\"a\")) + Guard.Modern(); }");

        _solution = (await new WorkspaceService().GetAsync(Path.Combine(_directory.FullName, "App", "App.csproj"))).Solution;
    }

    [OneTimeTearDown]
    public void Delete() => _directory.Delete(recursive: true);

    private Project Project(string name) => _solution.Projects.Single(project => project.Name == name);

    private DocumentId DocumentOf(string name) => _solution.Projects.SelectMany(project => project.Documents).Single(document => document.Name == name).Id;

    private static async Task<string[]> ErrorsAsync(Solution solution) =>
    [
        .. (await Roslynaut.Tools.DiagnosticsTool.CollectAsync(solution, null, DiagnosticSeverity.Error, analyzers: false, new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, System.Collections.Concurrent.ConcurrentQueue<Diagnostic>>(), CancellationToken.None)).Select(entry => $"{entry.Id} {entry.Message}"),
    ];

    [Test]
    public async Task Diagnostics_CompileAgainstTheFrameworkTheBuildReferences()
    {
        (await ErrorsAsync(_solution)).Should().BeEmpty();
        _solution.Projects.Select(project => project.Name).Should().BeEquivalentTo("App", "Lib", "Old");
    }

    [Test]
    public async Task Diagnostics_SeeEditsOfTheOtherFramework()
    {
        var removed = _solution.RemoveDocument(DocumentOf("Extra.cs"));
        (await ErrorsAsync(removed)).Should().Equal("CS0103 The name 'Extra' does not exist in the current context");

        var moved = removed.AddDocument(DocumentId.CreateNewId(Project("Lib").Id), "Moved.cs", "public static class Extra { public static int Value => 1; }",
            filePath: Path.Combine(_directory.FullName, "Lib", "Moved.cs"));
        (await ErrorsAsync(moved)).Should().BeEmpty();

        var renamed = _solution.WithDocumentText(DocumentOf("Guard.cs"), Microsoft.CodeAnalysis.Text.SourceText.From(
            (await _solution.GetDocument(DocumentOf("Guard.cs"))!.GetTextAsync()).ToString().Replace("Legacy", "Renamed")));
        (await ErrorsAsync(renamed)).Should().Equal("CS0117 'Guard' does not contain a definition for 'Legacy'");
    }

    // Against Lib as loaded, the compiler reports nothing here: the reference that does not fit hides it.
    [Test]
    public async Task DiagnosticsOfAFile_AreInTheSolutionsDocument()
    {
        var solution = _solution.WithDocumentText(DocumentOf("Uses.cs"), Microsoft.CodeAnalysis.Text.SourceText.From("public static class Uses { public static string Run(string value) => value + Guard.Modern(); }"));
        var document = solution.GetDocument(DocumentOf("Uses.cs"))!;

        var error = (await Roslynaut.Tools.DiagnosticsTool.GetAsync(document.Project, document, analyzers: false, CancellationToken.None))
            .Should().ContainSingle(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Subject;

        error.Id.Should().Be("CS0117");
        // Code fixes find the document by the tree.
        solution.GetDocument(error.Location.SourceTree)?.Id.Should().Be(document.Id);
    }

    [Test]
    public async Task AProjectThatReferencesAnotherFramework_IsEmitted()
    {
        using var assemblies = new AssemblyLoader();
        var symbols = await Roslynaut.Tools.SymbolTree.ResolveAsync(_solution, "Uses.Run", CancellationToken.None);

        var found = await Roslynaut.Tools.SymbolAssemblies.FindAsync(_solution, assemblies, symbols, null, optimize: false, CancellationToken.None);

        found.Should().ContainSingle().Which.Assembly.Module.Assembly.Name.Name.Should().Be("Old");
    }

    // A file that only the other framework compiles is in no project of the solution.
    [Test]
    public async Task AnEditOfAFileOfTheOtherFrameworkAlone_Reloads()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-other-file-");
        try
        {
            void Write(string path, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory.FullName, path))!);
                File.WriteAllText(Path.Combine(directory.FullName, path), text);
            }

            Write("Lib/Lib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'"><Compile Remove="Legacy.cs" /></ItemGroup>
                </Project>
                """);
            Write("Lib/Legacy.cs", "public static class Legacy { public static int Value => 1; }");
            Write("Old/Old.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
                </Project>
                """);
            Write("Old/Uses.cs", "public static class Uses { public static int Run() => Legacy.Value; }");
            var workspace = new WorkspaceService();
            async Task<string[]> LoadedErrorsAsync() => await ErrorsAsync((await workspace.GetAsync(Path.Combine(directory.FullName, "Old", "Old.csproj"))).Solution);

            (await LoadedErrorsAsync()).Should().BeEmpty();
            Write("Lib/Legacy.cs", "public static class Legacy { public static int Renamed => 1; }");

            string[] errors = [];
            for (var attempt = 0; attempt < 50 && errors.Length == 0; attempt++)
            {
                await Task.Delay(100);
                errors = await LoadedErrorsAsync();
            }

            errors.Should().Equal("CS0117 'Legacy' does not contain a definition for 'Value'");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

[NonParallelizable]
public class WorkspaceLoadErrorTests
{
    // A project whose design-time build fails before the compiler loads with no sources; its errors say why.
    [Test]
    public async Task Load_FailingProject_ReportsItsErrors()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-broken-");
        try
        {
            var project = Path.Combine(directory.FullName, "Broken.csproj");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Target Name="Break" BeforeTargets="CoreCompile"><Error Code="BRK001" Text="Broken on purpose." /></Target>
                </Project>
                """);
            var file = Path.Combine(directory.FullName, "Code.cs");
            File.WriteAllText(file, "class Code { }");

            var service = new WorkspaceService();
            var loaded = await service.GetAsync(project);

            Roslynaut.Tools.ProjectInfoTool.Summarize(loaded).Should().ContainSingle().Which.LoadErrors.Should().Equal("BRK001: Broken on purpose.");
            await service.Awaiting(service => service.GetDocumentAsync(project, file))
                .Should().ThrowAsync<ModelContextProtocol.McpException>().WithMessage("*did not load*Broken on purpose*");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // Buildalyzer would take Visual Studio's MSBuild.exe for a project whose file names no target framework, which fails where Build Tools
    // lack the .NET SDK resolver; this machine need not have Visual Studio for the choice to show.
    [Test]
    public void Environment_OfSdkProjectWithFrameworkFromImport_IsTheSdksMSBuild()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-imported-tfm-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "Directory.Build.props"),
                "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            var project = Path.Combine(directory.FullName, "Imported.csproj");
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk" ToolsVersion="15.0" />""");

            var environment = WorkspaceService.EnvironmentOf(new Buildalyzer.AnalyzerManager().GetProject(Buildalyzer.IO.IOPath.Parse(project))!,new Buildalyzer.Environment.EnvironmentOptions());

            environment.MsBuildExePath.Should().EndWith("MSBuild.dll").And.StartWith(Path.GetDirectoryName(DotnetCli.Executable));
            environment.DotnetExePath.Should().Be(DotnetCli.Executable);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

// Buildalyzer's parallel builds can throw now and then; the load should neither fail on that nor report PLINQ's AggregateException.
public class BuildAllTests
{
    [Test]
    public void BuildAll_ABuildThatThrowsOnce_IsBuiltAgain()
    {
        var attempts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        var built = WorkspaceService.BuildAll(["A", "B", "C"], project =>
            attempts.AddOrUpdate(project, 1, (_, count) => count + 1) == 1 && project == "B"
                ? throw new ArgumentException("Destination array was not long enough.")
                : project.ToLowerInvariant());

        built.Should().BeEquivalentTo([("A", "a"), ("B", "b"), ("C", "c")]);
        attempts.Should().BeEquivalentTo(new Dictionary<string, int> { ["A"] = 1, ["B"] = 2, ["C"] = 1 });
    }

    [Test]
    public void BuildAll_ABuildThatThrowsAgain_ThrowsItsOwnException()
    {
        var act = () => WorkspaceService.BuildAll(["A", "B"], project =>
            project == "B" ? throw new InvalidOperationException("Broken.") : project);

        act.Should().Throw<InvalidOperationException>().WithMessage("Broken.");
    }
}

[NonParallelizable]
public class WorkspaceOptionsTests
{
    // Code under #if for another framework or configuration only exists once the workspace loads with it.
    [Test]
    public async Task Configure_LoadsTheChosenFrameworkAndConfiguration_AndBack()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-tfm-");
        try
        {
            var project = Path.Combine(directory.FullName, "Multi.csproj");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks></PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(directory.FullName, "Code.cs"), """
                #if NET10_0_OR_GREATER
                public class Modern { }
                #else
                public class Legacy { }
                #endif
                #if DEBUG
                public class DebugOnly { }
                #endif
                """);

            var service = new WorkspaceService();
            async Task<string[]> TypesAsync(LoadedWorkspace loaded) =>
                [.. (await loaded.Solution.Projects.Single().GetCompilationAsync())!.Assembly.TypeNames.Where(name => name != "<Module>").Order()];

            (await TypesAsync(await service.GetAsync(project))).Should().Equal("DebugOnly", "Legacy");

            var loaded = await service.ConfigureAsync(project, new("net10.0", "Release"));
            (await TypesAsync(loaded)).Should().Equal("Modern");
            Roslynaut.Tools.WorkspaceOptionsTool.Describe(loaded).Should().ContainSingle().Which.Should().Match<Roslynaut.Tools.WorkspaceOptionsTool.LoadedProject>(
                loaded => loaded.TargetFramework == "net10.0" && loaded.TargetFrameworks.SequenceEqual(new[] { "netstandard2.0", "net10.0" }) && loaded.Configuration == "Release");
            (await TypesAsync(await service.GetAsync(project))).Should().Equal("Modern");

            (await TypesAsync(await service.ConfigureAsync(project, new()))).Should().Equal("DebugOnly", "Legacy");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

[NonParallelizable]
public class PropertyTraceTests
{
    [Test]
    public async Task Trace_ListsEveryDefinitionInOrder_AndTheValue()
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-trace-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "Directory.Build.props"), "<Project><PropertyGroup><LangVersion>12</LangVersion></PropertyGroup></Project>");
            var project = Path.Combine(directory.FullName, "P.csproj");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <PropertyGroup Condition="'$(Configuration)' == 'Release'"><LangVersion>13</LangVersion></PropertyGroup>
                  <Target Name="Bump"><PropertyGroup><LangVersion>14</LangVersion></PropertyGroup></Target>
                </Project>
                """);

            var trace = await Roslynaut.Tools.MsBuildPropertyTraceTool.TraceAsync(project, "LangVersion");

            trace.Value.Should().Be("12");
            trace.Definitions[0].Should().Match<Roslynaut.Tools.MsBuildPropertyTraceTool.PropertyDefinition>(
                definition => definition.File!.EndsWith("Directory.Build.props") && definition.Value == "12" && definition.Condition == null);
            trace.Definitions[1].Should().Match<Roslynaut.Tools.MsBuildPropertyTraceTool.PropertyDefinition>(
                definition => definition.File!.EndsWith("P.csproj") && definition.Value == "13" && definition.Condition!.Contains("Release"));
            trace.Definitions.Should().ContainSingle(definition => definition.Target == "Bump" && definition.Value == "14")
                .And.NotContain(definition => definition.Value == "$(LangVersion)");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
