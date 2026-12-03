using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol;
using Roslynaut.Tools;

namespace Roslynaut.Tests.Tools;

/// <summary>
/// Diagnostics that analyzers report in files that are not C# code, such as additional files and global configs, and their fixes: their
/// locations have a path and no syntax tree.
/// </summary>
public class AdditionalFileTests
{
    private DirectoryInfo _directory = null!;
    private string _first = null!;
    private string _second = null!;
    private Solution _solution = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("roslynaut-additional-");
        _first = Path.Combine(_directory.FullName, "first.ini");
        _second = Path.Combine(_directory.FullName, "second.ini");
        File.WriteAllText(_first, "a = 1,\nb = 2,\n");
        File.WriteAllText(_second, "c = 3,\n");

        var project = TestSolution.Create("class C { }").Projects.Single().AddAnalyzerReference(new AnalyzerImageReference([new TrailingCommaAnalyzer()]));
        project = project.AddAdditionalDocument("first.ini", SourceText.From(File.ReadAllText(_first), Encoding.UTF8), filePath: _first).Project;
        _solution = project.AddAdditionalDocument("second.ini", SourceText.From(File.ReadAllText(_second), Encoding.UTF8), filePath: _second).Project.Solution;
    }

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    private Task<IEnumerable<DiagnosticsTool.DiagnosticEntry>> Collect(string? filePath) => DiagnosticsTool.CollectAsync(_solution, filePath, DiagnosticSeverity.Hidden, true,
        new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, System.Collections.Concurrent.ConcurrentQueue<Diagnostic>>(), CancellationToken.None);

    // Each with its own location, so that those with the same message stay apart.
    [Test]
    public async Task Diagnostics_InAdditionalFiles_HaveTheirLocations()
    {
        (await Collect(null)).Where(entry => entry.Id == "TST100").Select(entry => entry.Location).Should().BeEquivalentTo([
            new SourceLocation(_first, 1, 6, "a = 1,"),
            new SourceLocation(_first, 2, 6, "b = 2,"),
            new SourceLocation(_second, 1, 6, "c = 3,"),
        ]);
    }

    [Test]
    public async Task Diagnostics_OfAnAdditionalFile_AreThoseInIt()
    {
        (await Collect(_second)).Select(entry => (entry.Id, entry.Location?.FilePath)).Should().Equal(("TST100", _second));
    }

    [Test]
    public async Task Document_OfAnAdditionalFile_IsNoCSharpDocument()
    {
        var act = () => WorkspaceService.GetDocumentAsync(_solution, _first, CancellationToken.None);

        (await act.Should().ThrowAsync<McpException>()).WithMessage("*is not C# code*");
    }

    // The fixer has no fix-all provider, as is common for fixers of such files; each fix applies, and all of them are written.
    [Test]
    public async Task FixAll_InAdditionalFiles_FixesEachAndWritesThem()
    {
        var (title, changed) = await new CodeActionService().FixAllAsync(_solution, null, "TST100", null, CancellationToken.None);

        title.Should().Be("Remove trailing comma");
        (await WorkspaceService.WriteChangesAsync(_solution, changed, CancellationToken.None)).Should().BeEquivalentTo(_first, _second);
        File.ReadAllText(_first).Should().Be("a = 1\nb = 2\n");
        File.ReadAllText(_second).Should().Be("c = 3\n");
    }

    [Test]
    public async Task FixAll_InOneAdditionalFile_LeavesTheOthers()
    {
        var document = await WorkspaceService.GetTextDocumentAsync(_solution, _first, CancellationToken.None);

        var (_, changed) = await new CodeActionService().FixAllAsync(_solution, document, "TST100", null, CancellationToken.None);

        (await WorkspaceService.WriteChangesAsync(_solution, changed, CancellationToken.None)).Should().Equal(_first);
        File.ReadAllText(_second).Should().Be("c = 3,\n");
    }

    [Test]
    public async Task CodeActions_InAnAdditionalFile_AreTheFixesOfItsLine()
    {
        var codeActions = new CodeActionService();
        var document = await WorkspaceService.GetTextDocumentAsync(_solution, _first, CancellationToken.None);
        var span = CodeActionsTool.SpanOf(await document.GetTextAsync(), _first, 2, null, null, null);

        var found = await codeActions.FindAsync(document, span, CancellationToken.None);

        found.Select(entry => (entry.Title, entry.Kind, entry.DiagnosticId)).Should().Equal(("Remove trailing comma", "Fix", "TST100"));
        var (_, changed) = await codeActions.ApplyAsync(_solution, found[0].Id, CancellationToken.None);
        await WorkspaceService.WriteChangesAsync(_solution, changed, CancellationToken.None);
        File.ReadAllText(_first).Should().Be("a = 1,\nb = 2\n");
    }

#pragma warning disable RS1036, RS1038, RS1041, RS2008 // A test analyzer: never loaded by a compiler, and never released.
    /// <summary>Reports a comma that ends a line of an additional file.</summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class TrailingCommaAnalyzer : DiagnosticAnalyzer
    {
        internal static readonly DiagnosticDescriptor Rule = new("TST100", "Trailing comma", "Remove trailing comma", "Test", DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterAdditionalFileAction(file =>
            {
                if (file.AdditionalFile.GetText(file.CancellationToken) is not { } text)
                    return;
                foreach (var line in text.Lines.Where(line => line.Span.Length > 0 && text[line.End - 1] == ','))
                {
                    var span = new TextSpan(line.End - 1, 1);
                    file.ReportDiagnostic(Diagnostic.Create(Rule, Location.Create(file.AdditionalFile.Path, span, text.Lines.GetLinePositionSpan(span))));
                }
            });
        }
    }
#pragma warning restore RS1036, RS1038, RS1041, RS2008

    /// <summary>Removes the comma, as fixers of additional files do: through the context's TextDocument, with no fix-all provider.</summary>
    [ExportCodeFixProvider(LanguageNames.CSharp, DocumentKinds = [nameof(TextDocumentKind.AdditionalDocument)])]
    private sealed class TrailingCommaFixer : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => [TrailingCommaAnalyzer.Rule.Id];

        public override FixAllProvider? GetFixAllProvider() => null;

        public override Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            var document = context.TextDocument;
            foreach (var diagnostic in context.Diagnostics)
            {
                context.RegisterCodeFix(CodeAction.Create("Remove trailing comma", async cancellationToken =>
                {
                    var text = (await document.GetTextAsync(cancellationToken)).WithChanges(new TextChange(diagnostic.Location.SourceSpan, ""));
                    return document.Project.Solution.WithAdditionalDocumentText(document.Id, text);
                }, "Remove trailing comma"), diagnostic);
            }

            return Task.CompletedTask;
        }
    }
}
