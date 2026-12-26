using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class WorkspaceSymbolsTool(WorkspaceService workspace, ResultCache cache) : IMcpTool
{
    public Delegate Handler => FindSymbolsAsync;

    [McpServerTool(Name = "workspace_symbols", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Searches type and member declarations by name, matching substrings and camel-case humps like an IDE's 'Go to symbol'; with "
        + "includeReferenced, also the types of the assemblies the projects reference, such as packages and the framework. Paged.")]
    private async Task<PagedResult<SymbolEntry>> FindSymbolsAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description("Name or pattern to search for, e.g. 'Workspace' or 'GDA' for 'GetDocumentAsync'. "
            + "May be qualified with namespaces and containing types, e.g. 'Tools.WorkspaceService.GetDocumentAsync'.")] string query,
        [Description("Also the types, not members, of referenced assemblies, after the solution's declarations, without locations: symbol_source, "
            + "definition and decompile read them by the path Container + '.' + Name.")] bool includeReferenced = false,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = ToolDefaults.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var solution = (await workspace.GetAsync(projectPath)).Solution;
        return await cache.GetPageAsync(solution, $"workspace_symbols|{query}|{includeReferenced}", page, pageSize,
            () => SearchAsync(solution, query, includeReferenced, cancellationToken));
    }

    // A file linked into several projects declares its symbols in each.
    internal static async Task<IEnumerable<SymbolEntry>> SearchAsync(Solution solution, string query, bool includeReferenced, CancellationToken cancellationToken)
    {
        var declared = (await SymbolFinder.FindSourceDeclarationsWithPatternAsync(solution, query, SymbolFilter.TypeAndMember, cancellationToken))
            .Select(symbol => SymbolEntry.From(symbol));
        if (!includeReferenced)
            return [.. declared.Distinct()];

        var (container, name) = query.LastIndexOf('.') is var dot and >= 0 ? (query[..dot], query[(dot + 1)..]) : ("", query);
        name = name.Split('<')[0].Trim();
        var referenced = (await SymbolTree.ReferencedTypesAsync(solution, cancellationToken))
            .Where(type => type.CanBeReferencedByName && IsMatch(type.Name, name) && IsIn(type.ContainingSymbol, container))
            .OrderBy(type => type.Name.Length).ThenBy(type => type.ToDisplayString(), StringComparer.Ordinal)
            .Select(type => SymbolEntry.From(type));
        return [.. declared.Concat(referenced).Distinct()];
    }

    /// <summary>
    /// Whether a name matches a pattern as the IDE's search does it, ignoring case: as a substring, or by the first letters of its camel-case
    /// humps, as GDA for GetDocumentAsync. ponytail: Roslyn's own pattern matcher, which the source search uses, is internal; this matches
    /// less, such as no misspellings or lowercase humps.
    /// </summary>
    internal static bool IsMatch(string name, string pattern) =>
        pattern.Length == 0 || name.Contains(pattern, StringComparison.OrdinalIgnoreCase)
        || pattern.Length > 1 && pattern.All(char.IsUpper) && string.Concat(name.Where((c, i) => i == 0 || char.IsUpper(c))).Contains(pattern, StringComparison.Ordinal);

    /// <summary>Whether a symbol's containers end with, or hold in a row, the dotted names of a qualified query, as 'Collections.Generic'.</summary>
    private static bool IsIn(ISymbol container, string names) =>
        names.Length == 0 || $".{container.ToDisplayString()}.".Contains($".{names}.", StringComparison.OrdinalIgnoreCase);
}
