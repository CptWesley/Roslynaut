using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class AssemblySourcesTool(WorkspaceService workspace, AssemblyLoader assemblies, AssemblyFinder finder, PdbService pdbs, ResultCache cache) : IMcpTool
{
    public Delegate Handler => ListAsync;

    [McpServerTool(Name = "assembly_sources", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Lists the source files of any .NET assembly, such as a build output or a NuGet package, from its PDB, which comes from "
        + "next to the assembly, from inside it, or from the Microsoft or NuGet symbol server. With a name, member or symbol, also returns their original source: embedded in the PDB, from disk, or "
        + "through SourceLink from the repository at the commit it was built from; Verified tells whether a file has the checksum the PDB records. "
        + "Unlike decompile, this keeps comments and original names, but lacks what the compiler synthesizes (records, async, lambdas) or IL "
        + "weavers add; PDBs usually embed the code of source generators. Paged.")]
    private async Task<PagedResult<SourceDocument>> ListAsync(
        [Description(AssemblyFinder.AssemblyOrSymbol)] string? assembly = null,
        [Description("Optional path, or part of it, of the files to return the source of, e.g. 'Parser.cs' or 'src/Json/'.")] string? name = null,
        [Description("Optional type or member whose files to return the source of, named as for decompile, e.g. 'JsonConvert' or 'JsonConvert.SerializeObject'.")]
        string? member = null,
        [Description(AssemblyFinder.ProjectOrSymbol)] string? projectPath = null,
        [Description("Instead of assembly and member: a type or member of an assembly the project references, by symbol path, such as "
            + "'JsonConvert.SerializeObject'; it picks the assembly, and the files that declare it.")] string? symbol = null,
        [Description(AssemblyFinder.TargetFramework)] string? targetFramework = null,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = ToolDefaults.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyCollection<string>? members = member is null ? null : [member];
        IReadOnlyList<string> paths;
        if (symbol is not null)
        {
            if (assembly is not null)
                throw new McpException("Pass assembly or symbol, not both: a symbol is read from the version the project references.");
            if (member is not null)
                throw new McpException("Pass member or symbol, not both.");

            var solution = (await workspace.GetAsync(projectPath ?? throw new McpException("Pass projectPath with symbol."))).Solution;
            (var path, members) = await AssemblyOfAsync(solution, assemblies, symbol, cancellationToken);
            paths = [path];
        }
        else if (assembly is null)
        {
            throw new McpException("Pass assembly, or projectPath and symbol.");
        }
        else
        {
            var found = member is null
                ? (await finder.OpenAsync(assembly, projectPath, targetFramework, cancellationToken)).Assemblies
                : (await finder.FindAsync(assembly, member, projectPath, targetFramework, dependencies: false, cancellationToken)).Found;
            paths = [.. found.Select(file => file.Path.Value)];
        }

        var symbols = new List<(string Path, Pdb Pdb)>();
        foreach (var path in paths)
        {
            if (await pdbs.FindPdbAsync(path, download: true, cancellationToken) is { } pdb)
                symbols.Add((path, pdb));
        }

        if (symbols.Count == 0)
            throw new McpException($"{string.Join(", ", paths)} has no PDB next to it, inside it or on the symbol servers: use decompile.");
        return await cache.GetPageAsync(symbols[0].Pdb, $"assembly_sources|{string.Join('|', paths)}|{name}|{string.Join('|', members ?? [])}", page, pageSize,
            () => Task.FromResult(symbols.SelectMany(file => List(assemblies, pdbs, file.Path, file.Pdb, name, members))));
    }

    /// <summary>
    /// The file with the code of the referenced assembly's symbols a path names, past type forwarders, and their documentation IDs. The
    /// solution's own symbols have their source in it.
    /// </summary>
    internal static async Task<(string Path, IReadOnlyCollection<string> Members)> AssemblyOfAsync(
        Solution solution, AssemblyLoader assemblies, string symbol, CancellationToken cancellationToken)
    {
        var symbols = await SymbolTree.ResolveAsync(solution, symbol, cancellationToken);
        if (symbols.FirstOrDefault(SymbolTree.IsInSource) is { } declared)
            throw new McpException($"{declared.ToDisplayString()} is declared in the solution: symbol_source gives its source.");

        var found = await SymbolAssemblies.FindAsync(solution, assemblies, symbols, null, optimize: false, cancellationToken);
        return found switch
        {
            [var (assembly, ids)] => (assembly.Path.Value, ids),
            [] => throw new McpException($"'{symbol}' is not a type or member of a referenced assembly with a file."),
            _ => throw new McpException($"'{symbol}' names symbols of {found.Count} assemblies: pick one by adding a parameter list."),
        };
    }

    /// <summary>The PDB's documents, described; those matching name or declaring a member fetched, with their text.</summary>
    internal static IEnumerable<SourceDocument> List(AssemblyLoader assemblies, PdbService pdbs, string path, Pdb pdb, string? name, IReadOnlyCollection<string>? members)
    {
        var documents = pdb.Documents.Where(document => name is null || pdb.NameOf(document).Contains(name, StringComparison.OrdinalIgnoreCase));
        if (members is not null)
        {
            var module = assemblies.Read(path).Module;
            List<MemberTokens> tokens;
            lock (module)
                tokens = [.. IlDisassembler.FindMembers(module, members).Select(IlDisassembler.TokensOf)];
            var declaring = tokens.SelectMany(pdb.DocumentsOf).ToHashSet();
            documents = documents.Where(declaring.Contains);
        }

        if (name is null && members is null)
            return documents.Select(document => PdbService.Describe(pdb, document));

        // Evaluation continues in later requests, so it runs without a request's token.
        // ponytail: downloads block a thread while a page evaluates; make EvaluatedEnumerable async if that gets slow.
        return documents.Select(document => pdbs.FetchAsync(pdb, document, CancellationToken.None).GetAwaiter().GetResult());
    }
}
