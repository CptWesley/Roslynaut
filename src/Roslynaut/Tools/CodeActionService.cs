using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol;

namespace Roslynaut.Tools;

/// <param name="Id">Identifies the action for apply_code_action, for as long as the code does not change.</param>
/// <param name="Kind">Fix, for a diagnostic, or Refactoring.</param>
public sealed record CodeActionEntry(string Id, string Title, string Kind, string? DiagnosticId);

/// <summary>
/// Finds Roslyn's code fixes and refactorings, the IDE's light bulb, and remembers them per solution snapshot, so they can be applied by id.
/// Providers come from Roslyn's own features and from the project's analyzer packages.
/// </summary>
public sealed class CodeActionService
{
    private static readonly Assembly[] Features = [Assembly.Load("Microsoft.CodeAnalysis.Features"), Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features")];

    private readonly ConditionalWeakTable<Solution, ConcurrentDictionary<string, CodeAction>> _actions = new();
    private readonly ConcurrentDictionary<Assembly, Providers> _providers = new();
    private int _lastId;

    /// <param name="document">C# code; or a file analyzers read, such as an additional file or a global config, which only has fixes.</param>
    public async Task<List<CodeActionEntry>> FindAsync(TextDocument document, TextSpan span, CancellationToken cancellationToken)
    {
        var providers = ProvidersOf(document.Project).ToList();

        var found = new List<(CodeAction Action, string? DiagnosticId)>();
        foreach (var diagnostic in (await DiagnosticsOfAsync(document, cancellationToken)).Where(diagnostic => diagnostic.Location.SourceSpan.IntersectsWith(span)))
        {
            foreach (var fixer in providers.SelectMany(provider => provider.Fixers).Where(fixer => fixer.FixableDiagnosticIds.Contains(diagnostic.Id)))
                await Try(fixer.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => found.Add((action, diagnostic.Id)), cancellationToken)));
        }

        if (document is Document code)
        {
            foreach (var refactoring in providers.SelectMany(provider => provider.Refactorings))
                await Try(refactoring.ComputeRefactoringsAsync(new CodeRefactoringContext(code, span, action => found.Add((action, null)), cancellationToken)));
        }

        var actions = _actions.GetOrCreateValue(document.Project.Solution);
        return
        [
            // Actions with options, such as "Change signature..." or "Extract interface...", ask an IDE dialog for them; this workspace has none.
            .. found.SelectMany(entry => Flatten(entry.Action, "").Select(action => (action.Action, action.Title, entry.DiagnosticId)))
                .Where(entry => entry.Action is not CodeActionWithOptions withOptions || DialogRefactorings.CanBuildOptions(withOptions))
                .Select(entry =>
            {
                var id = Interlocked.Increment(ref _lastId).ToString();
                actions[id] = entry.Action;
                return new CodeActionEntry(id, entry.Title, entry.DiagnosticId is null ? "Refactoring" : "Fix", entry.DiagnosticId);
            }),
        ];

        // A provider written for Visual Studio can need services this workspace does not have; its actions are then left out.
        async Task Try(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>The solution with the changes of a code action that <see cref="FindAsync"/> found for this same snapshot.</summary>
    /// <param name="members">For an action that picks members, such as "Generate overrides...": which ones, by name; all by default.</param>
    public async Task<(CodeAction Action, Solution Changed)> ApplyAsync(Solution solution, string id, CancellationToken cancellationToken, IReadOnlyList<string>? members = null)
    {
        if (string.IsNullOrEmpty(id) || !_actions.TryGetValue(solution, out var actions) || !actions.TryGetValue(id, out var action))
            throw new McpException($"No code action {id} for the current code: the code changed since code_actions found it, or the id is wrong. Ask code_actions again.");
        if (action is CodeActionWithOptions withOptions)
            return (action, await DialogRefactorings.ApplyWithOptionsAsync(withOptions, members, cancellationToken));

        var operations = await action.GetOperationsAsync(cancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().LastOrDefault()?.ChangedSolution;
        return (action, changed ?? throw new McpException($"'{action.Title}' does not change any code."));
    }

    /// <summary>
    /// The solution with every diagnostic of an id fixed at once, in a document or in the whole solution, by the first provider that can.
    /// </summary>
    /// <param name="title">Which of the fixes for the diagnostic to apply, when there are several; the first otherwise.</param>
    /// <param name="document">C# code; or a file analyzers read, such as an additional file or a global config.</param>
    public async Task<(string Title, Solution Changed)> FixAllAsync(
        Solution solution, TextDocument? document, string diagnosticId, string? title, CancellationToken cancellationToken)
    {
        var diagnostics = document is null ? [] : await DiagnosticsOfAsync(document, cancellationToken, diagnosticId);
        foreach (var project in document is null ? solution.Projects : [])
            diagnostics.AddRange((await DiagnosticsTool.GetAsync(project, null, analyzers: true, cancellationToken)).Where(diagnostic => diagnostic.Id == diagnosticId));

        // Analyzers report diagnostics in additional files, global configs and project files as in a file of no syntax tree.
        var inCode = diagnostics.Where(diagnostic => diagnostic.Location.IsInSource).ToList();
        var inFiles = diagnostics.Where(diagnostic => diagnostic.Location.Kind == LocationKind.ExternalFile).ToList();
        if (inCode.Count == 0 && inFiles.Count == 0)
            throw new McpException($"There are no {diagnosticId} diagnostics to fix.");

        var fixedCode = inCode.Count == 0 ? null : await FixAllInCodeAsync(solution, document as Document, inCode, diagnosticId, title, cancellationToken);
        var fixedFiles = inFiles.Count == 0 ? null : await FixEachInFilesAsync(solution, fixedCode?.Changed ?? solution, inFiles, title, cancellationToken);
        return fixedFiles is { } files ? (fixedCode?.Title ?? files.Title, files.Changed)
            : fixedCode ?? throw new McpException($"No fix can fix all {diagnosticId} diagnostics{(title is null ? "" : $" as '{title}'")}.");
    }

    /// <summary>
    /// The diagnostics of a document: of C# code, those of its syntax tree; of a file analyzers read, those its project's analyzers report in it.
    /// </summary>
    private static async Task<List<Diagnostic>> DiagnosticsOfAsync(TextDocument document, CancellationToken cancellationToken, string? diagnosticId = null)
    {
        var diagnostics = document is Document code
            ? await DiagnosticsTool.GetAsync(document.Project, code, analyzers: true, cancellationToken)
            : (await DiagnosticsTool.GetAsync(document.Project, null, analyzers: true, cancellationToken)).Where(diagnostic => DiagnosticsTool.IsIn(diagnostic, document.FilePath!)).ToList();
        return diagnosticId is null ? diagnostics : [.. diagnostics.Where(diagnostic => diagnostic.Id == diagnosticId)];
    }

    /// <summary>Fixes all diagnostics in C# code at once with the fix-all provider of the first fixer that has one and can.</summary>
    private async Task<(string Title, Solution Changed)?> FixAllInCodeAsync(
        Solution solution, Document? document, List<Diagnostic> diagnostics, string diagnosticId, string? title, CancellationToken cancellationToken)
    {
        var first = diagnostics[0];
        var firstDocument = solution.GetDocument(first.Location.SourceTree)!;
        foreach (var fixer in ProvidersOf(firstDocument.Project).SelectMany(provider => provider.Fixers).Where(fixer => fixer.FixableDiagnosticIds.Contains(diagnosticId)))
        {
            if (fixer.GetFixAllProvider() is not { } fixAll)
                continue;

            var actions = new List<CodeAction>();
            try
            {
                await fixer.RegisterCodeFixesAsync(new CodeFixContext(firstDocument, first, (action, _) => actions.Add(action), cancellationToken));
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (actions.SelectMany(action => Flatten(action, "")).FirstOrDefault(action => title is null || action.Title == title) is not ({ } chosen, var chosenTitle))
                continue;

            var scope = document is null ? FixAllScope.Solution : FixAllScope.Document;
            var context = new FixAllContext(firstDocument, fixer, scope, chosen.EquivalenceKey, [diagnosticId], new KnownDiagnostics(diagnostics), cancellationToken);
            if (await fixAll.GetFixAsync(context) is not { } fix)
                continue;

            var operations = await fix.GetOperationsAsync(cancellationToken);
            if (operations.OfType<ApplyChangesOperation>().LastOrDefault()?.ChangedSolution is { } changed)
                return (chosenTitle, changed);
        }

        return null;
    }

    /// <summary>
    /// Fixes diagnostics in files that are not C# code, such as additional files and global configs, one by one against the original snapshot,
    /// and merges the fixes' text changes into <paramref name="changed"/>: Roslyn's fix-all providers only take C# documents, and fixers for such
    /// files often have none. A change that overlaps one taken already is left out, as is a file that <paramref name="changed"/> changed already.
    /// </summary>
    private async Task<(string Title, Solution Changed)?> FixEachInFilesAsync(
        Solution original, Solution changed, List<Diagnostic> diagnostics, string? title, CancellationToken cancellationToken)
    {
        string? chosenTitle = null;
        var edits = new Dictionary<DocumentId, List<TextChange>>();
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Location.GetLineSpan().Path is not { Length: > 0 } path || WorkspaceService.TextDocumentOf(original, path) is not { } document)
                continue;

            foreach (var fixer in ProvidersOf(document.Project).SelectMany(provider => provider.Fixers).Where(fixer => fixer.FixableDiagnosticIds.Contains(diagnostic.Id)))
            {
                var actions = new List<CodeAction>();
                try
                {
                    await fixer.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), cancellationToken));
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }

                // The fix the first diagnostic got, for every other one.
                var wanted = title ?? chosenTitle;
                if (actions.SelectMany(action => Flatten(action, "")).FirstOrDefault(action => wanted is null || action.Title == wanted) is not ({ } chosen, var chosenActionTitle)
                    || (await chosen.GetOperationsAsync(cancellationToken)).OfType<ApplyChangesOperation>().LastOrDefault()?.ChangedSolution is not { } fixedSolution)
                    continue;

                chosenTitle ??= chosenActionTitle;
                foreach (var project in fixedSolution.GetChanges(original).GetProjectChanges())
                {
                    foreach (var id in project.GetChangedDocuments().Concat(project.GetChangedAdditionalDocuments()).Concat(project.GetChangedAnalyzerConfigDocuments()))
                    {
                        var changes = (await WorkspaceService.TextDocumentOf(fixedSolution, id)!.GetTextAsync(cancellationToken))
                            .GetTextChanges(await WorkspaceService.TextDocumentOf(original, id)!.GetTextAsync(cancellationToken));
                        (edits.TryGetValue(id, out var list) ? list : edits[id] = []).AddRange(changes);
                    }
                }

                break;
            }
        }

        if (chosenTitle is null)
            return null;

        foreach (var (id, changes) in edits)
        {
            var before = await WorkspaceService.TextDocumentOf(original, id)!.GetTextAsync(cancellationToken);
            if (WorkspaceService.TextDocumentOf(changed, id) is not { } current || !(await current.GetTextAsync(cancellationToken)).ContentEquals(before))
                continue;

            var merged = new List<TextChange>();
            foreach (var change in changes.Distinct().OrderBy(change => change.Span.Start).ThenBy(change => change.Span.End))
            {
                if (merged is [.., var last] && change.Span.Start < last.Span.End)
                    continue;
                merged.Add(change);
            }

            var text = before.WithChanges(merged);
            changed = current switch
            {
                Document => changed.WithDocumentText(id, text),
                AdditionalDocument => changed.WithAdditionalDocumentText(id, text),
                _ => changed.WithAnalyzerConfigDocumentText(id, text),
            };
        }

        return (chosenTitle, changed);
    }

    // An in-memory reference, as tests add, has no assembly of its own: its analyzers' assemblies stand for it.
    private IEnumerable<Providers> ProvidersOf(Project project) =>
        Features.Concat(project.AnalyzerReferences.SelectMany(reference => reference is AnalyzerFileReference file
                ? [file.GetAssembly()]
                : reference.GetAnalyzersForAllLanguages().Select(analyzer => analyzer.GetType().Assembly)))
            .Distinct()
            .Select(assembly => _providers.GetOrAdd(assembly, Discover));

    /// <summary>Hands a fix-all provider the diagnostics found already.</summary>
    private sealed class KnownDiagnostics(IReadOnlyList<Diagnostic> diagnostics) : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken)
        {
            var tree = await document.GetSyntaxTreeAsync(cancellationToken);
            return diagnostics.Where(diagnostic => diagnostic.Location.SourceTree == tree);
        }

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(diagnostics.Where(diagnostic => diagnostic.Location.SourceTree is { } tree && project.GetDocument(tree) is not null));
    }

    /// <summary>Actions that group others, such as "Suppress or configure issues", stand for their nested actions.</summary>
    private static IEnumerable<(CodeAction Action, string Title)> Flatten(CodeAction action, string prefix) =>
        action.NestedActions.IsEmpty
            ? [(action, prefix + action.Title)]
            : action.NestedActions.SelectMany(nested => Flatten(nested, $"{prefix}{action.Title}: "));

    /// <summary>Creates the C# code fix and refactoring providers of an assembly, as dotnet format does: by their parameterless constructors.</summary>
    private static Providers Discover(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = [.. e.Types.OfType<Type>()];
        }

        return new(
            [.. Create<CodeFixProvider>(types.Where(type => type.GetCustomAttribute<ExportCodeFixProviderAttribute>()?.Languages.Contains(LanguageNames.CSharp) == true))],
            [.. Create<CodeRefactoringProvider>(types.Where(type => type.GetCustomAttribute<ExportCodeRefactoringProviderAttribute>()?.Languages.Contains(LanguageNames.CSharp) == true))]);

        static IEnumerable<T> Create<T>(IEnumerable<Type> types) where T : class
        {
            foreach (var type in types.Where(type => !type.IsAbstract && !type.ContainsGenericParameters && typeof(T).IsAssignableFrom(type)))
            {
                T? provider = null;
                try
                {
                    provider = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes)?.Invoke(null) as T;
                }
                catch (TargetInvocationException)
                {
                }

                if (provider is not null)
                    yield return provider;
            }
        }
    }

    private sealed record Providers(ImmutableArray<CodeFixProvider> Fixers, ImmutableArray<CodeRefactoringProvider> Refactorings);
}
