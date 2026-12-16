using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Buildalyzer;
using Buildalyzer.Environment;
using Buildalyzer.IO;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using ProjectInfo = Microsoft.CodeAnalysis.ProjectInfo;
using ModelContextProtocol;
using Roslynaut.Tools;

namespace Roslynaut;

/// <summary>How to load a project or solution.</summary>
/// <param name="TargetFramework">The framework to load projects with several for, such as net48; those without it load their first.</param>
/// <param name="Configuration">The build configuration, such as Release; by default the projects' own, usually Debug.</param>
public sealed record LoadSettings(string? TargetFramework = null, string? Configuration = null);

/// <summary>A Roslyn solution plus the MSBuild design-time build results it was created from.</summary>
/// <param name="LoadErrors">
/// The MSBuild errors of the projects whose design-time build gave no compiler command line, by project path. Such a project has no sources,
/// so without these errors it just looks empty.
/// </param>
/// <param name="Warnings">
/// What the compiler warns of where this server's compiler sees a project otherwise than the SDK's does, by project path: options of its command
/// line that it does not know, such as a newer language version, and analyzers or generators that do not load, which add theirs as they load.
/// </param>
public sealed record LoadedWorkspace(
    Solution Solution, IReadOnlyList<IAnalyzerResult> Results, IReadOnlyDictionary<string, IReadOnlyList<string>> LoadErrors,
    IReadOnlyDictionary<string, ConcurrentQueue<Diagnostic>> Warnings)
{
    /// <summary>A sentence on the projects that did not load, to add to errors they may explain; empty if all loaded.</summary>
    public string LoadErrorNote => LoadErrors.Count == 0 ? "" :
        $" These projects did not load: {string.Join("; ", LoadErrors.Select(project => $"{project.Key}: {string.Join(" ", project.Value)}"))}";
}

/// <summary>
/// Loads projects and solutions through Buildalyzer and keeps the resulting Roslyn workspaces in sync with the file system:
/// file watchers queue changed, added and deleted C# files for the next call, and project or build file changes trigger a reload.
/// </summary>
public sealed class WorkspaceService
{
    private readonly ConcurrentDictionary<string, TrackedWorkspace> _workspaces = new(StringComparer.OrdinalIgnoreCase);

    public Task<LoadedWorkspace> GetAsync(string projectPath)
    {
        var workspace = _workspaces.GetOrAdd(ProjectOrSolution(projectPath), key => new TrackedWorkspace(key));
        return Task.Run(workspace.Sync);
    }

    /// <summary>Reloads a project or solution with other settings, which later calls with its path then get.</summary>
    public Task<LoadedWorkspace> ConfigureAsync(string projectPath, LoadSettings settings)
    {
        var path = ProjectOrSolution(projectPath);
        _workspaces.GetOrAdd(path, key => new TrackedWorkspace(key)).Configure(settings);
        return GetAsync(path);
    }

    // Anything else, such as a source file or a solution filter, fails to load with no more than an XML error.
    private static string ProjectOrSolution(string projectPath)
    {
        var path = Path.GetFullPath(projectPath);
        if (!File.Exists(path))
            throw new McpException(Directory.Exists(path) ? $"{path} is a directory; pass the .csproj, .sln or .slnx file in it." : $"Project or solution not found: {path}");
        return LanguageOf(path) is not null || Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx"
            ? path
            : throw new McpException($"{path} is not a project or solution; pass a .csproj, .sln or .slnx file.");
    }

    public async Task<Document> GetDocumentAsync(string projectPath, string filePath, CancellationToken cancellationToken = default)
    {
        var loaded = await GetAsync(projectPath);
        try
        {
            return await GetDocumentAsync(loaded.Solution, filePath, cancellationToken);
        }
        catch (McpException e) when (loaded.LoadErrors.Count > 0)
        {
            throw new McpException(e.Message + loaded.LoadErrorNote);
        }
    }

    /// <inheritdoc cref="GetTextDocumentAsync(Solution, string, CancellationToken)"/>
    public async Task<TextDocument> GetTextDocumentAsync(string projectPath, string filePath, CancellationToken cancellationToken = default)
    {
        var loaded = await GetAsync(projectPath);
        try
        {
            return await GetTextDocumentAsync(loaded.Solution, filePath, cancellationToken);
        }
        catch (McpException e) when (loaded.LoadErrors.Count > 0)
        {
            throw new McpException(e.Message + loaded.LoadErrorNote);
        }
    }

    /// <summary>
    /// A file of the solution to fix diagnostics in: C# code that can be edited, or else a file analyzers read, such as an additional file or a
    /// global config.
    /// </summary>
    public static async Task<TextDocument> GetTextDocumentAsync(Solution solution, string filePath, CancellationToken cancellationToken) =>
        TextDocumentOf(solution, filePath) is { } document and not Document ? document : Editable(await GetDocumentAsync(solution, filePath, cancellationToken));

    /// <summary>A document of the solution by its path; or a source generator's, by the path that locations in it give, which is not on disk.</summary>
    public static async Task<Document> GetDocumentAsync(Solution solution, string filePath, CancellationToken cancellationToken)
    {
        // The path's ids include those of additional files and analyzer configs, which are no Documents.
        if (solution.GetDocumentIdsWithFilePath(Path.GetFullPath(filePath)).Select(solution.GetDocument).OfType<Document>().FirstOrDefault() is { } document)
            return document;

        // ponytail: the paths are relative, so one generator's file in several projects has one path, and the first project's wins; give each
        // project a GeneratedFilesOutputDirectory of its own if that matters.
        foreach (var project in solution.Projects)
        {
            foreach (var generated in await project.GetSourceGeneratedDocumentsAsync(cancellationToken))
            {
                if (generated.FilePath is { } path && Path.GetFullPath(path).Equals(Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase))
                    return generated;
            }
        }

        throw new McpException(TextDocumentOf(solution, filePath) is null
            ? $"'{filePath}' is not part of the loaded project or solution."
            : $"'{filePath}' is not C# code but a file the analyzers read; this tool works on C# files.");
    }

    /// <summary>
    /// A document of the solution by its path, of any kind: C# code first, else an additional file, else an analyzer config, such as a
    /// .globalconfig, which analyzers can report diagnostics in too. Null if the solution has none.
    /// </summary>
    public static TextDocument? TextDocumentOf(Solution solution, string filePath)
    {
        var documents = solution.GetDocumentIdsWithFilePath(Path.GetFullPath(filePath)).Select(id => TextDocumentOf(solution, id)).OfType<TextDocument>().ToList();
        return documents.OfType<Document>().FirstOrDefault() ?? documents.OfType<AdditionalDocument>().FirstOrDefault() ?? documents.FirstOrDefault();
    }

    /// <summary>A document of the solution of any kind by its id, as Roslyn's own Solution.GetTextDocument, which is internal, gives it.</summary>
    public static TextDocument? TextDocumentOf(Solution solution, DocumentId id) =>
        solution.GetDocument(id) ?? solution.GetAdditionalDocument(id) ?? (TextDocument?)solution.GetAnalyzerConfigDocument(id);

    /// <summary>The document, if code can be edited in it: not a source generator's output.</summary>
    public static Document Editable(Document document) => document is SourceGeneratedDocument
        ? throw new McpException($"'{document.FilePath}' is the output of a source generator, which cannot be edited.")
        : document;

    /// <summary>
    /// Whether a syntax tree is code that people wrote, as Roslyn's analyzers tell it from generated code: a document of the solution, not from a
    /// source generator, not generated_code in .editorconfig, and without the name of a generated file, such as .g.cs or .designer.cs, or an
    /// &lt;auto-generated&gt; comment at its top.
    /// </summary>
    public static bool IsWrittenCode(Solution solution, SyntaxTree? tree)
    {
        if (tree is null || solution.GetDocument(tree) is not { } document || document is SourceGeneratedDocument)
            return false;

        switch (document.Project.CompilationOptions?.SyntaxTreeOptionsProvider?.IsGenerated(tree, CancellationToken.None))
        {
            case GeneratedKind.MarkedGenerated:
                return false;
            case GeneratedKind.NotGenerated:
                return true;
        }

        var name = Path.GetFileNameWithoutExtension(tree.FilePath) ?? "";
        if (name.StartsWith("TemporaryGeneratedFile_", StringComparison.OrdinalIgnoreCase)
            || new[] { ".designer", ".generated", ".g", ".g.i" }.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            return false;

        return !tree.GetRoot().GetLeadingTrivia().Any(trivia => trivia.ToString() is var comment
            && (comment.Contains("<autogenerated", StringComparison.OrdinalIgnoreCase) || comment.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)));
    }

    // Edits write one at a time, so that no other write comes between an edit's check of the files and its own write.
    private static readonly SemaphoreSlim Writing = new(1, 1);

    /// <summary>
    /// Writes the documents that differ between two snapshots to disk, from where the file watchers bring them into the workspace.
    /// A renamed document moves its file. Returns the paths written or deleted. Writes nothing if a file changed since the first snapshot.
    /// </summary>
    public static async Task<IReadOnlyList<string>> WriteChangesAsync(Solution before, Solution after, CancellationToken cancellationToken)
    {
        var writes = new List<(string Path, string Text, TextDocument? Original)>();
        var removals = new List<Document>();
        foreach (var project in after.GetChanges(before).GetProjectChanges())
        {
            // Code fixes for analyzers' diagnostics in them can change additional files and analyzer configs too.
            foreach (var id in project.GetChangedDocuments().Concat(project.GetAddedDocuments())
                .Concat(project.GetChangedAdditionalDocuments()).Concat(project.GetChangedAnalyzerConfigDocuments()))
            {
                var (original, document) = (TextDocumentOf(before, id), TextDocumentOf(after, id)!);
                var path = original?.FilePath is { } oldPath
                    ? Path.Combine(Path.GetDirectoryName(oldPath)!, document.Name)
                    : document.FilePath ?? (project.NewProject.FilePath is { } projectPath ? Path.Combine([Path.GetDirectoryName(projectPath)!, .. document.Folders, document.Name]) : null);
                if (path is null)
                    continue;

                // A new file takes the line ends of the project's files.
                var text = (await document.GetTextAsync(cancellationToken)).ToString();
                if ((original ?? project.OldProject.Documents.FirstOrDefault()) is { } model)
                    text = WithLineEndsOf((await model.GetTextAsync(cancellationToken)).ToString(), text);
                writes.Add((path, text, original));
            }

            removals.AddRange(project.GetRemovedDocuments().Select(id => before.GetDocument(id)).OfType<Document>().Where(document => document.FilePath is not null));
        }

        await Writing.WaitAsync(cancellationToken);
        try
        {
            // Another edit, or an editor, may have written the files since the snapshot was taken; writing would undo what it wrote.
            foreach (var original in writes.Select(write => write.Original).OfType<TextDocument>().Concat(removals).Where(document => document.FilePath is not null))
            {
                if (!File.Exists(original.FilePath) || !Read(original.FilePath!).ContentEquals(await original.GetTextAsync(cancellationToken)))
                    throw new McpException($"'{original.FilePath}' changed after this edit read it, as by another edit or an editor at the same time, so nothing was written: try again.");
            }

            foreach (var (path, _, original) in writes.Where(write => !write.Path.Equals(write.Original?.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                if (File.Exists(path))
                    throw new McpException($"'{path}' already exists, so nothing was written.");
            }

            var written = new List<string>();
            foreach (var (path, text, original) in writes)
            {
                // A file in Windows-1252 stays so, unless the edit brings in characters it has none of.
                var encoding = original is not null && (await original.GetTextAsync(cancellationToken)).Encoding?.CodePage == 1252 && Windows1252.GetString(Windows1252.GetBytes(text)) == text
                    ? Windows1252
                    : EncodingOf(original?.FilePath ?? path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // A new name that only differs in case would otherwise keep the old one, where file names ignore case.
                if (original?.FilePath is { } renamed && renamed.Equals(path, StringComparison.OrdinalIgnoreCase) && !renamed.Equals(path, StringComparison.Ordinal))
                    File.Move(renamed, path);
                await File.WriteAllTextAsync(path, text, encoding, cancellationToken);
                if (original?.FilePath is { } moved && !moved.Equals(path, StringComparison.OrdinalIgnoreCase))
                    File.Delete(moved);
                written.Add(path);
            }

            foreach (var removed in removals.Select(document => document.FilePath!).Where(File.Exists))
            {
                File.Delete(removed);
                written.Add(removed);
            }

            // A file linked into several projects is a document of each.
            return [.. written.Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        finally
        {
            Writing.Release();
        }
    }

    /// <summary>
    /// The encoding of a file by its byte order mark, so rewriting it keeps that; UTF-8 without one otherwise.
    /// Not the encoding of the document's text, which documents that tools add have none of.
    /// </summary>
    private static Encoding EncodingOf(string path)
    {
        var bom = new byte[3];
        var length = 0;
        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            length = stream.Read(bom);
        }

        return bom.AsSpan(0, length) switch
        {
            [0xEF, 0xBB, 0xBF] => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            [0xFF, 0xFE, ..] => Encoding.Unicode,
            [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode,
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
    }

    /// <summary>
    /// A document's new text with the line ends its old text had, if those were of one kind: Roslyn writes the platform's line ends into code
    /// it formats or generates, which would mix them into a file with the other kind.
    /// </summary>
    internal static string WithLineEndsOf(string original, string text)
    {
        var crlf = (original.Length - original.Replace("\r\n", "").Length) / 2;
        var lf = original.Count(c => c == '\n') - crlf;
        return (crlf, lf) switch
        {
            (0, > 0) => text.Replace("\r\n", "\n"),
            (> 0, 0) => text.Replace("\r\n", "\n").Replace("\n", "\r\n"),
            _ => text,
        };
    }

    /// <summary>The symbols a symbol path names, or else the symbol at a position, with the solution snapshot they come from.</summary>
    public async Task<(Solution Solution, IReadOnlyList<ISymbol> Symbols)> ResolveAsync(
        string projectPath, string? symbol, string? filePath, int? line, int? column, CancellationToken cancellationToken)
    {
        if (symbol is not null)
        {
            var solution = (await GetAsync(projectPath)).Solution;
            return (solution, await SymbolTree.ResolveAsync(solution, symbol, cancellationToken));
        }

        if (filePath is null || line is null || column is null)
            throw new McpException("Pass a symbol path, or a filePath with a line and column.");

        var document = await GetDocumentAsync(projectPath, filePath);
        return (document.Project.Solution, [await GetSymbolAtAsync(document, line.Value, column.Value, cancellationToken)]);
    }

    public static async Task<ISymbol> GetSymbolAtAsync(Document document, int line, int column, CancellationToken cancellationToken)
    {
        var position = PositionOf(await document.GetTextAsync(cancellationToken), line, column, document.FilePath);
        var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, cancellationToken)
            ?? await DeclaredAtAsync(document, position, cancellationToken)
            ?? throw new McpException($"No symbol found at {document.FilePath}:{line}:{column}.");

        // A name in a tuple, as in (a, b) = (b, a), also declares the tuple's element of that name; what it refers to is meant.
        if (symbol is IFieldSymbol { ContainingType.IsTupleType: true }
            && (await document.GetSyntaxRootAsync(cancellationToken))!.FindToken(position).Parent is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax } name
            && (await document.GetSemanticModelAsync(cancellationToken))!.GetSymbolInfo(name, cancellationToken).Symbol is { } referenced)
            return referenced;
        return symbol;
    }

    /// <summary>
    /// The declaration whose location is at a position where no name is, as results give a conversion operator's location by its type, such
    /// as the tuple of implicit operator (int, int).
    /// </summary>
    private static async Task<ISymbol?> DeclaredAtAsync(Document document, int position, CancellationToken cancellationToken)
    {
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        return (await document.GetSyntaxRootAsync(cancellationToken))!.FindToken(position).Parent?.AncestorsAndSelf()
            .Select(node => model.GetDeclaredSymbol(node, cancellationToken))
            .FirstOrDefault(declared => declared?.Locations.Any(location => location.SourceTree == model.SyntaxTree && location.SourceSpan.Contains(position)) == true);
    }

    /// <summary>The offset of a 1-based line and column in a text.</summary>
    public static int PositionOf(SourceText text, int line, int column, string? filePath)
    {
        if (line < 1 || line > text.Lines.Count || column < 1 || column > text.Lines[line - 1].SpanIncludingLineBreak.Length + 1)
            throw new McpException($"Position {line}:{column} is outside '{filePath}'.");

        return text.Lines[line - 1].Start + column - 1;
    }

    /// <summary>The span from the start of one 1-based line to the end of another.</summary>
    public static TextSpan LinesOf(SourceText text, int startLine, int endLine, string? filePath)
    {
        if (endLine < startLine)
            throw new McpException($"The last line, {endLine}, comes before the first, {startLine}.");
        if (startLine < 1 || endLine > text.Lines.Count)
            throw new McpException($"Lines {startLine} to {endLine} are outside '{filePath}', which has {text.Lines.Count} lines.");

        return TextSpan.FromBounds(text.Lines[startLine - 1].Start, text.Lines[endLine - 1].End);
    }

    /// <summary>A loaded workspace plus the file watchers that queue changes for it.</summary>
    private sealed class TrackedWorkspace(string path)
    {
        private readonly Lock _lock = new();
        private readonly ConcurrentQueue<(string Path, bool Created)> _changes = new();
        private FileSystemWatcher[]? _watchers;
        private HashSet<string> _analyzers = [];
        private LoadedWorkspace? _loaded;
        private LoadSettings _settings = new();
        private int _overflowed;

        /// <summary>Takes other settings, which the next call loads with.</summary>
        public void Configure(LoadSettings settings)
        {
            lock (_lock)
            {
                _settings = settings;
                _loaded = null;
            }
        }

        /// <summary>Applies the changes queued since the previous call, loading or reloading the workspace when needed.</summary>
        public LoadedWorkspace Sync()
        {
            lock (_lock)
            {
                if (_loaded is null || Interlocked.Exchange(ref _overflowed, 0) == 1)
                    return Reload();

                var changes = TakeChanges(_loaded.Solution);

                // ponytail: any project or build file change reloads everything; reload only the affected projects if that gets slow.
                // A rebuilt analyzer or generator, such as one of the solution's projects, runs after a reload, with a new loader.
                // A file only another framework of a project compiles is in no project of the solution that could take the change.
                if (changes.Keys.Any(file => IsBuildFile(file) || _analyzers.Contains(file) || OtherFrameworksOf(_loaded.Solution)?.Files.Contains(file) == true) || changes.Any(change => change.Value && OnlyMsBuildPlaces(_loaded, change.Key, changes)))
                    return Reload();

                if (changes.Count == 0)
                    return _loaded;

                try
                {
                    return _loaded = _loaded with { Solution = Apply(_loaded.Solution, changes) };
                }
                catch
                {
                    // Typically a file still locked by its writer: keep the changes for the next call.
                    foreach (var (file, created) in changes)
                        _changes.Enqueue((file, created));
                    throw;
                }
            }
        }

        private LoadedWorkspace Reload()
        {
            // On the first load, already watch the project or solution directory so edits made while loading are not lost.
            _watchers ??= [Watch(Path.GetDirectoryName(path)!)];
            _changes.Clear();
            _overflowed = 0;

            var loaded = Load(path, _settings);
            var previous = _watchers;
            var roots = GetRoots(loaded.Solution);
            _watchers =
            [
                .. roots.Select(root => Watch(root)),
                .. BuildFilesOutside(loaded, roots).Select(file => Watch(Path.GetDirectoryName(file)!, Path.GetFileName(file))),
                .. SourceDirectoriesOutside(loaded.Solution, roots).Select(directory => Watch(directory, "*.cs")),
            ];
            foreach (var watcher in previous)
                watcher.Dispose();

            // Also those that do not exist yet, as before the first build of a generator project. ponytail: only those in the watched directories.
            _analyzers = new(loaded.Results.SelectMany(result => result.AnalyzerReferences.Select(file => Path.GetFullPath(file, Path.GetDirectoryName(result.ProjectFilePath)!))),
                StringComparer.OrdinalIgnoreCase);
            return _loaded = loaded;
        }

        /// <summary>Watches a directory with its subdirectories, or the files in it that a filter, such as a file name, matches.</summary>
        private FileSystemWatcher Watch(string root, string? filter = null)
        {
            var watcher = new FileSystemWatcher(root, filter ?? "*")
            {
                IncludeSubdirectories = filter is null,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            };
            watcher.Created += (_, e) => Enqueue(root, e.FullPath, created: true);
            watcher.Changed += (_, e) => Enqueue(root, e.FullPath, created: false);
            watcher.Deleted += (_, e) => Enqueue(root, e.FullPath, created: false);
            watcher.Renamed += (_, e) =>
            {
                Enqueue(root, e.OldFullPath, created: false);
                Enqueue(root, e.FullPath, created: true);
            };

            // ponytail: a buffer overflow loses events, so everything is reloaded.
            watcher.Error += (_, _) => Interlocked.Exchange(ref _overflowed, 1);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private void Enqueue(string root, string file, bool created)
        {
            var ignored = !_analyzers.Contains(file) && (Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Any(segment => IsSkipped(segment))
                || (!IsTracked(file) && File.Exists(file)));
            if (!ignored)
                _changes.Enqueue((file, created));
        }

        /// <summary>Drains the queue into tracked files and whether each was created.</summary>
        private Dictionary<string, bool> TakeChanges(Solution solution)
        {
            var changes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            void Mark(string file, bool created) => changes[file] = created || changes.GetValueOrDefault(file);

            while (_changes.TryDequeue(out var change))
            {
                if (Directory.Exists(change.Path))
                {
                    // A directory that was created or moved in brings its files without events of their own.
                    if (change.Created)
                        foreach (var file in Enumerate(change.Path))
                            Mark(file, created: true);
                }
                else if (IsTracked(change.Path) || _analyzers.Contains(change.Path))
                {
                    Mark(change.Path, change.Created);
                }
                else
                {
                    // A directory that was deleted or moved out only reports itself.
                    var known = solution.Projects.SelectMany(project => project.Documents.Select(document => document.FilePath).Append(project.FilePath));
                    foreach (var file in known.OfType<string>().Where(file => IsUnder(file, change.Path)))
                        Mark(file, created: false);
                }
            }

            return changes;
        }

        private static Solution Apply(Solution solution, Dictionary<string, bool> changes)
        {
            foreach (var (file, created) in changes)
            {
                var ids = solution.GetDocumentIdsWithFilePath(file);
                if (!File.Exists(file))
                    solution = solution.RemoveDocuments(ids);
                else if (!ids.IsEmpty)
                    solution = solution.WithDocumentText(ids, Read(file));
                // A new file joins the deepest enclosing project, as with default globbing, where OnlyMsBuildPlaces has not reloaded instead.
                else if (created && FindOwner(solution, file) is { } project)
                    solution = project.AddDocument(Path.GetFileName(file), Read(file), FoldersOf(project.FilePath!, file), file).Project.Solution;
            }

            // Apply to the workspace too, so it does not keep the previous snapshot alive.
            solution.Workspace.TryApplyChanges(solution);
            return solution.Workspace.CurrentSolution;
        }

        /// <summary>The directories to watch: the solution's and the projects', without nested duplicates.</summary>
        private string[] GetRoots(Solution solution)
        {
            var directories = solution.Projects.Select(project => Path.GetDirectoryName(project.FilePath))
                .Append(Path.GetDirectoryName(path))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return [.. directories.Where(directory => !directories.Any(other => IsUnder(directory, other)))];
        }

        /// <summary>
        /// The build files the projects read from outside the watched directories, usually above them: Directory.Build.props and .targets,
        /// Directory.Packages.props, and analyzer configuration such as a repository's .editorconfig.
        /// ponytail: only those that exist when the workspace loads; one created later above the projects needs another reload to count.
        /// </summary>
        private static IEnumerable<string> BuildFilesOutside(LoadedWorkspace loaded, string[] roots) =>
            loaded.Results.SelectMany(result => new[] { "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath" }.Select(result.GetProperty))
                .Concat(loaded.Solution.Projects.SelectMany(project => project.AnalyzerConfigDocuments.Select(document => document.FilePath)))
                .OfType<string>()
                .Where(file => file.Length > 0 && File.Exists(file) && !roots.Any(root => IsUnder(file, root)))
                .Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The directories of the source files the projects compile from outside the watched directories, such as files shared between
        /// projects through Compile items with a relative path, or a package's content files.
        /// </summary>
        private static IEnumerable<string> SourceDirectoriesOutside(Solution solution, string[] roots) =>
            solution.Projects.SelectMany(project => project.Documents.Select(document => document.FilePath))
                .OfType<string>()
                .Where(file => !roots.Any(root => IsUnder(file, root)))
                .Select(file => Path.GetDirectoryName(file)!)
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase);

        private static IEnumerable<string> Enumerate(string directory) =>
            new FileSystemEnumerable<string>(directory, (ref FileSystemEntry entry) => entry.ToFullPath(), new() { RecurseSubdirectories = true, IgnoreInaccessible = true })
            {
                ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsSkipped(entry.FileName),
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && IsTracked(entry.ToFullPath()),
            };

        private static bool IsSkipped(ReadOnlySpan<char> directory) => directory is "bin" or "obj" or ".git" or ".vs" or "node_modules";

        private static bool IsTracked(string file) => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || IsBuildFile(file);

        // Analyzer configuration counts as well: it feeds the diagnostic severities of the compiler arguments.
        private static bool IsBuildFile(string file) =>
            Path.GetExtension(file).ToLowerInvariant() is ".csproj" or ".props" or ".targets" or ".sln" or ".slnx" or ".editorconfig" or ".globalconfig";

        /// <summary>
        /// Whether only MSBuild can tell which project a created C# file joins, if any: when its project lists its files itself, or leaves out files
        /// beside the new one or in the nearest directory above it that has any, as a Compile Remove does. Else it joins as default globbing has it.
        /// ponytail: a Compile Remove of a directory without files yet goes unseen, so a file created there joins.
        /// </summary>
        private static bool OnlyMsBuildPlaces(LoadedWorkspace loaded, string file, Dictionary<string, bool> changes)
        {
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(file) || !loaded.Solution.GetDocumentIdsWithFilePath(file).IsEmpty
                || FindOwner(loaded.Solution, file) is not { FilePath: { } projectFile } project)
                return false;

            var result = loaded.Results.FirstOrDefault(result => result.ProjectFilePath.Equals(projectFile, StringComparison.OrdinalIgnoreCase));
            if (new[] { "EnableDefaultItems", "EnableDefaultCompileItems" }.Any(property => !string.Equals(result?.GetProperty(property), "true", StringComparison.OrdinalIgnoreCase)))
                return true;

            var compiled = project.Documents.Select(document => document.FilePath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var directory = Path.GetDirectoryName(file)!; ; directory = Path.GetDirectoryName(directory)!)
            {
                var others = Directory.EnumerateFiles(directory, "*.cs").Where(other => !changes.GetValueOrDefault(other)).ToList();
                if (others.Any(other => !compiled.Contains(other)))
                    return true;
                if (others.Count > 0 || !IsUnder(directory, Path.GetDirectoryName(projectFile)!))
                    return false;
            }
        }

        private static Project? FindOwner(Solution solution, string file) => solution.Projects
            .Where(project => project.Language == LanguageNames.CSharp && project.FilePath is not null && IsUnder(file, Path.GetDirectoryName(project.FilePath)!))
            .MaxBy(project => Path.GetDirectoryName(project.FilePath)!.Length);
    }

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The code page the compiler reads a file in that has no byte order mark and is not UTF-8, as older files often are.</summary>
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    // From a stream, so the text gets an encoding: compilations cannot emit debug information without one. Sharing writes, so that reading a
    // file does not keep an edit or an editor from writing it; a write while reading changes the file again, which the watchers report.
    // ponytail: a project's CodePage property, which changes what the compiler falls back on, is not read.
    internal static SourceText Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return SourceText.From(stream, StrictUtf8);
        }
        catch (DecoderFallbackException)
        {
            stream.Position = 0;
            return SourceText.From(stream, Windows1252);
        }
    }

    /// <summary>The folders of a file below its project's directory, such as ["Models", "Orders"]; none for build output in bin and obj.</summary>
    private static string[] FoldersOf(string projectPath, string? filePath)
    {
        var relative = filePath is null ? ".." : Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, Path.GetDirectoryName(filePath)!);
        string[] folders = relative == "." ? [] : relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return folders is [] or [".." or "bin" or "obj", ..] || Path.IsPathRooted(relative) ? [] : folders;
    }

    /// <summary>
    /// A reference to an assembly, with the documentation comments of the XML file next to it, as NuGet packages and reference packs ship them;
    /// without those, referenced symbols are undocumented.
    /// </summary>
    internal static PortableExecutableReference ReferenceTo(string path, MetadataReferenceProperties properties = default) =>
        MetadataReference.CreateFromFile(path, properties, Path.ChangeExtension(path, ".xml") is var xml && File.Exists(xml) ? XmlDocumentationProvider.CreateFromFile(xml) : null);

    private static LoadedWorkspace Load(string path, LoadSettings settings)
    {
        var isSolution = Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";
        var manager = isSolution ? new AnalyzerManager(IOPath.Parse(path)) : new AnalyzerManager();

        // Buildalyzer 9 defaults to "Clean;Build", and Clean deletes the analyzed project's build output.
        // Run Compile instead; a missing input file keeps CoreCompile (and so the compiler arguments) from being skipped as up to date.
        var options = new EnvironmentOptions();
        options.TargetsToBuild.Clear();
        options.TargetsToBuild.Add("Compile");
        options.GlobalProperties["NonExistentFile"] = Path.Combine("__NonExistentSubDir__", "__NonExistentFile__");
        if (settings.Configuration is { } configuration)
            options.GlobalProperties["Configuration"] = configuration;

        // A build that restores restores the projects it references too, so builds in parallel restore a project they share at the same time,
        // and one of them then misses its assets file (NETSDK1004) and gives no compiler command line. Restore once first; if that fails,
        // each build restores for itself, which reports the errors per project.
        string[] restore = ["restore", path, "-v:q", .. settings.Configuration is { } restored ? [$"-p:Configuration={restored}"] : Array.Empty<string>()];
        if (DotnetCli.RunAsync(restore, TimeSpan.FromMinutes(10), CancellationToken.None, workingDirectory: Path.GetDirectoryName(path)).GetAwaiter().GetResult().ExitCode == 0)
            options.Restore = false;

        // Build level by level, following project references (Buildalyzer's addProjectReferences would build them with the defaults above).
        // Like Buildalyzer's own GetWorkspace: builds run in parallel and take the first target framework of each project, or the chosen one.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<IAnalyzerResult>();
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        // A .slnx gives paths as written, such as dir/../Lib/Lib.csproj, which a build of it does not report results for.
        var pending = (isSolution ? manager.Projects.Keys.Select(Path.GetFullPath) : [path]).Where(seen.Add).ToList();
        while (pending.Count > 0)
        {
            var built = BuildAll(pending, project => Build(manager.GetProject(IOPath.Parse(project)), options, settings.TargetFramework));
            foreach (var (project, (_, projectErrors)) in built.Where(project => project.Build.Result is not { CompilerArguments.Length: > 0 } && LanguageOf(project.Path) is not null))
                errors[project] = projectErrors.Count > 0 ? projectErrors : [SdkProblemOf(project) ?? "The design-time build gave no compiler command line."];

            var analyzed = built.Select(project => project.Build.Result).OfType<IAnalyzerResult>().ToList();
            results.AddRange(analyzed);
            pending = analyzed.SelectMany(result => result.ProjectReferences).Select(Path.GetFullPath).Where(seen.Add).ToList();
        }

        var projects = results.Where(result => LanguageOf(result.ProjectFilePath) is not null)
            .Select(result => (Result: result, Id: ProjectId.CreateNewId(result.ProjectFilePath)))
            .ToList();

        // The compiler gets a referenced project's reference assembly, or the assembly itself when it has none.
        var outputs = new Dictionary<string, ProjectId>(StringComparer.OrdinalIgnoreCase);
        foreach (var (result, id) in projects)
        {
            foreach (var output in OutputsOf(result))
                outputs.TryAdd(output, id);
        }

        // A project for several frameworks loads for one, and a project that references it gets the output for the nearest to its own framework,
        // which is elsewhere: an assembly of the project's file name in its output directories is the project too.
        // ponytail: navigation from the referencing project then sees the code as loaded for the other framework; only what compiles it
        // (AsBuiltAsync) gets the right one. A project per framework in the solution would do so everywhere, and list its code as often.
        // MSBuild's defaults are bin\ and obj\, on Linux and macOS too, where a backslash is part of a name.
        var outputDirectories = projects.Select(project => (project.Id, Name: project.Result.GetProperty("TargetFileName"), Directories: new[] { "BaseOutputPath", "BaseIntermediateOutputPath" }
                .Select(project.Result.GetProperty).Where(directory => !string.IsNullOrEmpty(directory))
                .Select(directory => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory!.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(project.Result.ProjectFilePath)!))).ToList()))
            .Where(project => !string.IsNullOrEmpty(project.Name))
            .ToList();
        ProjectId? ProjectWithOutput(string file) => outputs.TryGetValue(file, out var id) ? id
            : outputDirectories.FirstOrDefault(project => project.Name!.Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)
                && project.Directories.Any(directory => IsUnder(file, directory))).Id;

        // Those other frameworks, with the ones that they reference in turn.
        var others = new List<(IAnalyzerResult Result, ProjectId Id, ProjectId Main)>();
        var otherOutputs = new Dictionary<string, (ProjectId Id, ProjectId Main)>(StringComparer.OrdinalIgnoreCase);
        var loadedResults = projects.ToDictionary(project => project.Id, project => project.Result);
        var tried = new HashSet<(ProjectId Main, string Framework)>();
        for (var referencing = results; referencing.Count > 0;)
        {
            var missing = referencing.SelectMany(ReferencesOf).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(file => !outputs.ContainsKey(file))
                .Select(file => (Main: ProjectWithOutput(file), File: file))
                .Where(output => output.Main is not null)
                .Select(output => (Main: output.Main!, Framework: OtherFrameworkOf(loadedResults[output.Main!], output.File)))
                .Where(output => output.Framework is not null && tried.Add((output.Main, output.Framework)))
                .ToLookup(output => loadedResults[output.Main].ProjectFilePath, StringComparer.OrdinalIgnoreCase);
            var built = BuildAll([.. missing.Select(project => project.Key)], project => manager.GetProject(IOPath.Parse(project)) is { } analyzer
                ? missing[project].Select(output => (output.Main, Result: analyzer.Build(output.Framework!, EnvironmentOf(analyzer, options)).FirstOrDefault())).ToList()
                : []);

            // One that does not build keeps the framework that loaded.
            referencing = [];
            foreach (var (main, result) in built.SelectMany(project => project.Build))
            {
                if (result is not { CompilerArguments.Length: > 0 })
                    continue;

                var id = ProjectId.CreateNewId($"{result.ProjectFilePath} ({result.TargetFramework})");
                others.Add((result, id, main));
                referencing.Add(result);
                foreach (var output in OutputsOf(result))
                    otherOutputs.TryAdd(output, (id, main));
            }
        }

        var workspace = new SettableWorkspace();
        // A new loader per load picks up rebuilt generators after a reload.
        // ponytail: assemblies of earlier loads stay loaded; a collectible load context per load if that memory matters.
        var loader = NonLockingAnalyzerLoader();

        // One reference per file for all projects: each would read the file again, and Roslyn gives a project copies of the symbols of a
        // referenced project whose references are not the same as its own. A new one per load picks up changed files after a reload.
        var references = new Dictionary<string, PortableExecutableReference>(StringComparer.OrdinalIgnoreCase);
        MetadataReference Reference(string path, MetadataReferenceProperties properties)
        {
            if (!references.TryGetValue(path, out var reference))
                references[path] = reference = ReferenceTo(path);
            return reference.WithProperties(properties);
        }

        var warnings = projects.ToDictionary(project => project.Result.ProjectFilePath, _ => new ConcurrentQueue<Diagnostic>(), StringComparer.OrdinalIgnoreCase);
        workspace.Set(projects.Aggregate(workspace.CurrentSolution, (solution, project) =>
            solution.AddProject(ProjectOf(project.Result, project.Id, ProjectWithOutput, loader, Reference, warnings[project.Result.ProjectFilePath]))));
        if (others.Count > 0)
        {
            workspace.OtherFrameworks = new(
                [
                    .. others.Select(other => new OtherFramework(
                        // Its warnings are those of the project as it loaded.
                        ProjectOf(other.Result, other.Id, file => otherOutputs.TryGetValue(file, out var output) ? output.Id : ProjectWithOutput(file), loader, Reference, new()),
                        other.Main,
                        workspace.CurrentSolution.GetProject(other.Main)!.Documents.Select(document => document.FilePath!).ToHashSet(StringComparer.OrdinalIgnoreCase))),
                ],
                projects.SelectMany(project => ReferencesOf(project.Result).Where(otherOutputs.ContainsKey)
                        .Select(file => (Key: (project.Id, otherOutputs[file].Main), Other: otherOutputs[file].Id)))
                    .DistinctBy(reference => reference.Key)
                    .ToDictionary(reference => reference.Key, reference => reference.Other));
        }

        return new(workspace.CurrentSolution, results, errors, warnings);
    }

    /// <summary>What a project builds that other projects reference: its reference assembly, if it has one, and the assembly itself.</summary>
    private static IEnumerable<string> OutputsOf(IAnalyzerResult result) =>
        new[] { result.GetProperty("TargetRefPath"), result.GetProperty("TargetPath") }.Where(output => !string.IsNullOrEmpty(output))!;

    /// <summary>The framework that an output of a project is built for, by the directory it is in, if that is another than the project loaded for.</summary>
    private static string? OtherFrameworkOf(IAnalyzerResult result, string output)
    {
        var frameworks = result.GetProperty("TargetFrameworks")?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var framework = output.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Reverse()
            .Select(directory => frameworks.FirstOrDefault(framework => framework.Equals(directory, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(framework => framework is not null);
        return string.Equals(framework, result.TargetFramework, StringComparison.OrdinalIgnoreCase) ? null : framework;
    }

    private static OtherFrameworks? OtherFrameworksOf(Solution solution) => (solution.Workspace as SettableWorkspace)?.OtherFrameworks;

    private static readonly ConditionalWeakTable<Solution, Task<Solution>> AsBuilt = new();

    /// <summary>
    /// The project with the references its build has: to a project for several frameworks as built for the one nearest to its own, where the
    /// solution has it as loaded for another. For what compiles a project: a reference to the wrong framework gives a false error (CS1705), and
    /// keeps the compiler from reporting what is wrong with the code that uses it. The project's documents stay the solution's; the solution
    /// around it has those other projects added.
    /// </summary>
    internal static async Task<Project> AsBuiltAsync(Project project)
    {
        var solution = project.Solution;
        if (OtherFrameworksOf(solution) is not { } others || solution.ContainsProject(others.Projects[0].Info.Id))
            return project;

        return (await AsBuilt.GetValue(solution, key => AsBuiltAsync(key, others))).GetProject(project.Id)!;
    }

    /// <summary>The compilation of a project with the references its build has, see <see cref="AsBuiltAsync(Project)"/>.</summary>
    internal static async Task<Compilation> CompilationAsBuiltAsync(Project project, CancellationToken cancellationToken) =>
        (await (await AsBuiltAsync(project)).GetCompilationAsync(cancellationToken))!;

    // ponytail: parses the other frameworks' files again for every snapshot; keep their syntax trees by text if that gets slow.
    private static async Task<Solution> AsBuiltAsync(Solution solution, OtherFrameworks others)
    {
        var built = solution;
        foreach (var (info, main, mainFiles) in others.Projects)
        {
            // The files it shares with the project as loaded, as they are now: edited, removed or added since.
            var current = (solution.GetProject(main)?.Documents ?? []).Where(document => document.FilePath is not null)
                .DistinctBy(document => document.FilePath, StringComparer.OrdinalIgnoreCase).ToDictionary(document => document.FilePath!, StringComparer.OrdinalIgnoreCase);
            var documents = new List<DocumentInfo>();
            foreach (var document in info.Documents.Where(document => current.ContainsKey(document.FilePath!) || !mainFiles.Contains(document.FilePath!)))
                documents.Add(current.TryGetValue(document.FilePath!, out var shared) ? document.WithTextLoader(await LoaderOfAsync(shared)) : document);
            foreach (var added in current.Values.Where(document => !mainFiles.Contains(document.FilePath!)))
                documents.Add(DocumentInfo.Create(DocumentId.CreateNewId(info.Id), added.Name, added.Folders, loader: await LoaderOfAsync(added), filePath: added.FilePath));
            built = built.AddProject(info.WithDocuments(documents));
        }

        foreach (var project in solution.Projects.Where(project => project.ProjectReferences.Any(reference => others.References.ContainsKey((project.Id, reference.ProjectId)))))
        {
            built = built.WithProjectReferences(project.Id, project.ProjectReferences.Select(reference =>
                others.References.TryGetValue((project.Id, reference.ProjectId), out var other) ? new ProjectReference(other, reference.Aliases, reference.EmbedInteropTypes) : reference));
        }

        return built;

        static async Task<TextLoader> LoaderOfAsync(Document document) =>
            TextLoader.From(TextAndVersion.Create(await document.GetTextAsync(), VersionStamp.Create(), document.FilePath));
    }

    /// <summary>
    /// Why dotnet does not run in a project's directory, such as a global.json that asks for an SDK that is not installed, which keeps MSBuild
    /// from starting at all, so the build has no errors to tell; null if it runs.
    /// </summary>
    private static string? SdkProblemOf(string project)
    {
        var (exitCode, output) = DotnetCli.RunAsync(["--version"], TimeSpan.FromMinutes(1), CancellationToken.None, workingDirectory: Path.GetDirectoryName(project))
            .GetAwaiter().GetResult();
        if (exitCode == 0)
            return null;

        // Such as "Install the [8.0.100] .NET SDK or update [C:\src\global.json] to match an installed SDK."
        return output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("Install the ", StringComparison.Ordinal)) is { } advice
            ? $"A compatible .NET SDK was not found. {advice}"
            : $"dotnet does not run in {Path.GetDirectoryName(project)}: {BuildTool.Tail(output)}";
    }

    private static readonly Version? CompilerVersion = typeof(Compilation).Assembly.GetName().Version;

    /// <summary>
    /// A reference to an analyzer assembly that warns, as the compiler does, when its analyzers and generators do not load, such as when it
    /// is built for a newer compiler than this server's: Roslyn only raises an event as it loads them, and leaves them out.
    /// </summary>
    private static AnalyzerFileReference AnalyzerReferenceTo(string file, IAnalyzerAssemblyLoader loader, ConcurrentQueue<Diagnostic> warnings)
    {
        var reference = new AnalyzerFileReference(file, loader);
        reference.AnalyzerLoadFailed += (_, e) => warnings.Enqueue(e.ErrorCode == AnalyzerLoadFailureEventArgs.FailureErrorCode.ReferencesNewerCompiler
            ? Warning("CS9057", $"The analyzer assembly '{file}' references version '{e.ReferencedCompilerVersion}' of the compiler, which is newer than "
                + $"Roslynaut's, version '{CompilerVersion}': its analyzers and source generators do not run here, so the code they generate is missing.")
            : Warning("CS8034", $"Unable to load analyzer assembly {file}{(e.TypeName is null ? "" : $" ({e.TypeName})")}: {e.Message}"));
        return reference;
    }

    private static Diagnostic Warning(string id, string message) =>
        Diagnostic.Create(new DiagnosticDescriptor(id, id, "{0}", "Compiler", DiagnosticSeverity.Warning, isEnabledByDefault: true), Location.None, message);

    /// <summary>
    /// Roslyn's analyzer loader that shadow-copies analyzers and generators on Windows and loads them from streams elsewhere. The workspace's
    /// IAnalyzerService loader loads them in place and locks them, so builds that write them fail (MSB3027) while the server runs. It is internal.
    /// </summary>
    internal static IAnalyzerAssemblyLoader NonLockingAnalyzerLoader() =>
        (IAnalyzerAssemblyLoader)typeof(AnalyzerFileReference).Assembly.GetType("Microsoft.CodeAnalysis.AnalyzerAssemblyLoader", throwOnError: true)!
            .GetMethod("CreateNonLockingLoader", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [Path.Combine(Path.GetTempPath(), "Roslynaut", "Analyzers"), null, null, null])!;

    private static string? LanguageOf(string projectPath) => Path.GetExtension(projectPath).ToLowerInvariant() switch
    {
        ".csproj" => LanguageNames.CSharp,
        ".vbproj" => LanguageNames.VisualBasic,
        _ => null,
    };

    /// <summary>
    /// A project as the compiler sees it, from the compiler command line of its build; empty if the build did not get that far.
    /// Not Buildalyzer.Workspaces' AddToWorkspace, which keeps few compiler options (not even AllowUnsafeBlocks or NoWarn), no analyzer
    /// configuration, folders or default namespace, reads files as UTF-16, and references projects the compiler does not get, such as
    /// source generators (ReferenceOutputAssembly="false").
    /// </summary>
    /// <param name="projectWithOutput">The project whose output a file is, which references between projects point to; null for other files.</param>
    /// <param name="referenceTo">Makes the reference to a file, with properties.</param>
    /// <param name="warnings">Takes what this server's compiler does not take as the SDK's does.</param>
    private static ProjectInfo ProjectOf(
        IAnalyzerResult result, ProjectId id, Func<string, ProjectId?> projectWithOutput, IAnalyzerAssemblyLoader loader, Func<string, MetadataReferenceProperties, MetadataReference> referenceTo,
        ConcurrentQueue<Diagnostic> warnings)
    {
        var (name, language) = (Path.GetFileNameWithoutExtension(result.ProjectFilePath), LanguageOf(result.ProjectFilePath)!);
        var targetPath = result.GetProperty("TargetPath") is { Length: > 0 } target ? target : null;
        var project = ProjectInfo.Create(id, VersionStamp.Create(), name, name, language, result.ProjectFilePath, targetPath);
        if (result.CompilerArguments.Length == 0)
            return project;

        var directory = Path.GetDirectoryName(result.ProjectFilePath)!;
        var arguments = Parse(result);
        // An SDK newer than this server's compiler can pass options it does not know, such as /langversion:15.0, which it leaves out.
        foreach (var error in arguments.Errors.Where(error => error.Severity == DiagnosticSeverity.Error))
            warnings.Enqueue(Warning(error.Id, $"{error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)} Roslynaut's compiler, version '{CompilerVersion}', reads the project without it."));
        IEnumerable<DocumentInfo> Documents(IEnumerable<string> files) => files.Select(file => Path.GetFullPath(file, directory)).Where(File.Exists)
            .Select(file => DocumentInfo.Create(DocumentId.CreateNewId(id, file), Path.GetFileName(file), FoldersOf(result.ProjectFilePath, file),
                loader: TextLoader.From(TextAndVersion.Create(Read(file), VersionStamp.Create(), file)), filePath: file));
        // A command line can name a reference twice, as Visual Basic's does with the VB runtime, which a project cannot have.
        var references = arguments.MetadataReferences.Select(reference => (Path: Path.GetFullPath(reference.Reference, directory), reference.Properties)).Distinct()
            .Select(reference => (reference.Path, reference.Properties, Project: projectWithOutput(reference.Path))).ToList();

        // Without a documentation file to write, the compiler skips documentation comments; an IDE parses them, for the documentation it shows.
        var parseOptions = arguments.ParseOptions.DocumentationMode == DocumentationMode.None ? arguments.ParseOptions.WithDocumentationMode(DocumentationMode.Parse) : arguments.ParseOptions;

        return project
            .WithAssemblyName(arguments.CompilationName ?? name)
            .WithCompilationOptions(arguments.CompilationOptions.WithStrongNameProvider(new DesktopStrongNameProvider(arguments.KeyFileSearchPaths)))
            .WithParseOptions(parseOptions)
            .WithDocuments(Documents(arguments.SourceFiles.Select(file => file.Path)))
            .WithAdditionalDocuments(Documents(arguments.AdditionalFiles.Select(file => file.Path)))
            .WithAnalyzerConfigDocuments(Documents(arguments.AnalyzerConfigPaths))
            .WithProjectReferences(references.Where(reference => reference.Project is not null)
                .Select(reference => new ProjectReference(reference.Project!, reference.Properties.Aliases, reference.Properties.EmbedInteropTypes)))
            .WithMetadataReferences(references.Where(reference => reference.Project is null && File.Exists(reference.Path))
                .Select(reference => referenceTo(reference.Path, reference.Properties)))
            .WithAnalyzerReferences(arguments.AnalyzerReferences.Select(reference => Path.GetFullPath(reference.FilePath, directory)).Where(File.Exists)
                .Select(file => AnalyzerReferenceTo(file, loader, warnings)))
            .WithDefaultNamespace(result.GetProperty("RootNamespace"));
    }

    /// <summary>The files a project's compiler command line references; none if it has no command line, or is of another language.</summary>
    private static IEnumerable<string> ReferencesOf(IAnalyzerResult result) => LanguageOf(result.ProjectFilePath) is null || result.CompilerArguments.Length == 0
        ? []
        : Parse(result).MetadataReferences.Select(reference => Path.GetFullPath(reference.Reference, Path.GetDirectoryName(result.ProjectFilePath)!));

    /// <summary>The compiler command line of a C# or Visual Basic project.</summary>
    private static CommandLineArguments Parse(IAnalyzerResult result)
    {
        CommandLineParser parser = LanguageOf(result.ProjectFilePath) == LanguageNames.CSharp ? CSharpCommandLineParser.Default : VisualBasicCommandLineParser.Default;
        return parser.Parse(result.CompilerArguments, Path.GetDirectoryName(result.ProjectFilePath)!, sdkDirectory: null, additionalReferenceDirectories: null);
    }

    /// <summary>
    /// Builds the projects in parallel. Buildalyzer is not wholly thread-safe there (Buildalyzer#138), so a build that throws gets one more go
    /// once the others are done, on its own; one that throws again fails the load with its own exception, not PLINQ's AggregateException.
    /// </summary>
    internal static List<(string Path, T Build)> BuildAll<T>(IReadOnlyList<string> projects, Func<string, T> build) =>
    [
        .. projects.AsParallel()
            .Select(project =>
            {
                try
                {
                    return (Path: project, Built: true, Build: build(project));
                }
                catch (Exception)
                {
                    return (Path: project, Built: false, Build: default(T)!);
                }
            })
            .ToList()
            .Select(attempt => (attempt.Path, attempt.Built ? attempt.Build : build(attempt.Path))),
    ];

    /// <summary>
    /// Builds a project for the chosen target framework if it has that one, else for its first. Buildalyzer builds without one, and then a
    /// project with TargetFrameworks (even just one) builds as the outer build, which only dispatches to a build per framework and has no Compile
    /// target. The frameworks can come from an import, which Buildalyzer's project file reader misses, so take them from that first build.
    /// </summary>
    /// <returns>The result, and the build's errors if it gave no compiler command line, such as when restore did not run.</returns>
    /// <param name="analyzer">Null for a project of a solution that is missing on disk.</param>
    private static (IAnalyzerResult? Result, IReadOnlyList<string> Errors) Build(IProjectAnalyzer? analyzer, EnvironmentOptions options, string? targetFramework)
    {
        if (analyzer is null)
            return (null, ["The project file does not exist."]);

        var environment = EnvironmentOf(analyzer, options);
        var results = analyzer.Build(environment);
        if (results.FirstOrDefault() is { CompilerArguments.Length: 0 } outer
            && outer.GetProperty("TargetFrameworks")?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is [var first, ..] frameworks)
            results = analyzer.Build(frameworks.FirstOrDefault(framework => string.Equals(framework, targetFramework, StringComparison.OrdinalIgnoreCase)) ?? first, environment);

        var result = results.FirstOrDefault();
        return (result, result is { CompilerArguments.Length: > 0 }
            ? []
            : [.. results.BuildEventArguments.OfType<BuildErrorEventArgs>().Select(error => error.Code is { Length: > 0 } ? $"{error.Code}: {error.Message}" : $"{error.Message}").Distinct()]);
    }

    /// <summary>
    /// The .NET SDK's MSBuild for an SDK-style project, the one global.json picks, as dotnet build uses. Buildalyzer reads the project file
    /// without evaluating it, and takes Visual Studio's MSBuild.exe when it finds no target framework there (as when Directory.Build.props sets
    /// it), a ToolsVersion, or only .NET Framework ones; Visual Studio Build Tools without the .NET SDK component then cannot resolve
    /// Microsoft.NET.Sdk (MSB4236). Other projects, and an SDK that does not run here, get Buildalyzer's choice.
    /// </summary>
    internal static BuildEnvironment EnvironmentOf(IProjectAnalyzer analyzer, EnvironmentOptions options)
    {
        if (!analyzer.ProjectFile.UsesSdk)
            return analyzer.EnvironmentFactory.GetBuildEnvironment(options)!;

        var (exitCode, output) = DotnetCli.RunAsync(["--version"], TimeSpan.FromMinutes(1), CancellationToken.None, workingDirectory: Path.GetDirectoryName(analyzer.ProjectFile.Path))
            .GetAwaiter().GetResult();
        var sdk = Path.Combine(Path.GetDirectoryName(DotnetCli.Executable)!, "sdk", output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "");
        if (exitCode != 0 || !File.Exists(Path.Combine(sdk, "MSBuild.dll")))
            return analyzer.EnvironmentFactory.GetBuildEnvironment(options)!;

        // What Buildalyzer's own environment for the .NET SDK sets.
        return new BuildEnvironment(options.DesignTime, options.Restore, [.. options.TargetsToBuild], Path.Combine(sdk, "MSBuild.dll"), DotnetCli.Executable,
            options.Arguments, options.GlobalProperties, new Dictionary<string, string>(options.EnvironmentVariables)
            {
                ["MSBuildExtensionsPath"] = sdk,
                ["MSBuildSDKsPath"] = Path.Combine(sdk, "Sdks"),
                ["COREHOST_TRACE"] = "0",
                ["DOTNET_HOST_PATH"] = DotnetCli.Executable,
            }, options.WorkingDirectory);
    }
}

/// <summary>
/// Like <see cref="AdhocWorkspace"/>, which is sealed, an in-memory workspace that takes any change; and also changes TryApplyChanges
/// ignores, such as a project's default namespace.
/// </summary>
internal sealed class SettableWorkspace() : Workspace(MefHostServices.DefaultHost, "Custom")
{
    public override bool CanApplyChange(ApplyChangesKind feature) => true;

    public void Set(Solution solution) => SetCurrentSolution(solution);

    /// <summary>The projects as built for other frameworks than the solution has them for, where projects reference those; null if none do.</summary>
    public OtherFrameworks? OtherFrameworks { get; set; }
}

/// <param name="References">The project of these that a project of the solution references, by its id and that of the project it references there.</param>
internal sealed record OtherFrameworks(IReadOnlyList<OtherFramework> Projects, IReadOnlyDictionary<(ProjectId Project, ProjectId Reference), ProjectId> References)
{
    /// <summary>The files that only the other frameworks compile.</summary>
    public IReadOnlySet<string> Files { get; } = Projects.SelectMany(project => project.Info.Documents.Select(document => document.FilePath!).Where(file => !project.MainFiles.Contains(file)))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A project as built for another framework than the solution has it for.</summary>
/// <param name="Main">The project in the solution.</param>
/// <param name="MainFiles">The files of that project when it loaded.</param>
internal sealed record OtherFramework(ProjectInfo Info, ProjectId Main, IReadOnlySet<string> MainFiles);
