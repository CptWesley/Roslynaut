using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class UnusedSymbolsTool(WorkspaceService workspace, ResultCache cache) : IMcpTool
{
    public Delegate Handler => FindUnusedAsync;

    [McpServerTool(Name = "unused_symbols", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Finds types and members declared in source that nothing references, not even the code under #if that the load leaves out; "
        + "the members of an unused type are left out, and so is generated code. Public ones are left out unless asked for, as they can be used "
        + "from outside. So are overrides, interface implementations, "
        + "constructors, entry points and their types, and symbols with attributes, as frameworks, serializers or reflection may use those. Paged.")]
    private async Task<PagedResult<SymbolEntry>> FindUnusedAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description("Optional path of a C# file, or a symbol path, to search within. " + ToolDefaults.SymbolPath)] string? scope = null,
        [Description("Include symbols that are visible outside the assembly too.")] bool includePublic = false,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = ToolDefaults.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var solution = (await workspace.GetAsync(projectPath)).Solution;
        return await cache.GetPageAsync(solution, $"unused_symbols|{scope}|{includePublic}", page, pageSize,
            () => FindAsync(solution, scope, includePublic, cancellationToken));
    }

    // ponytail: one reference search per candidate; index all references once if this gets slow on big solutions.
    internal static async Task<IEnumerable<SymbolEntry>> FindAsync(Solution solution, string? scope, bool includePublic, CancellationToken cancellationToken)
    {
        IAsyncEnumerable<ISymbol> symbols;
        if (scope is not null && scope.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            // In the order of the file, so types before their members too.
            var root = await (await WorkspaceService.GetDocumentAsync(solution, scope, cancellationToken)).GetSyntaxRootAsync(cancellationToken);
            symbols = (await SymbolTree.GetDeclaredInAsync(solution, [root!], cancellationToken)).ToAsyncEnumerable();
        }
        else
        {
            var roots = scope is null
                ? await SymbolTree.GetRootNamespacesAsync(solution, cancellationToken)
                : await SymbolTree.ResolveScopeAsync(solution, scope, cancellationToken);
            symbols = SymbolTree.GetDescendantsAsync(solution, roots, includeLocals: false, cancellationToken);
        }

        // The runtime uses entry points and their types, such as the Program of top-level statements.
        var entryPoints = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var project in solution.Projects)
        {
            if ((await project.GetCompilationAsync(cancellationToken))?.GetEntryPoint(cancellationToken) is { } entryPoint)
                entryPoints.UnionWith([entryPoint, entryPoint.ContainingType]);
        }

        // Breadth first, so types come before their members.
        var unused = new List<ISymbol>();
        await foreach (var symbol in symbols)
        {
            if (!IsCandidate(solution, symbol, includePublic) || entryPoints.Contains(symbol) || unused.Contains(symbol.ContainingType, SymbolEqualityComparer.Default))
                continue;

            // Code that #if leaves out of this load, such as another target framework's, may use it too.
            if (!await IsReferencedAsync(symbol, solution, cancellationToken) && !await AreExtensionsUsedAsync(symbol, solution, cancellationToken)
                && (await RenameSymbolTool.InactiveMentionsAsync(solution, symbol, cancellationToken)).Count == 0)
                unused.Add(symbol);
        }

        return unused.Select(symbol => SymbolEntry.From(symbol));
    }

    private static async Task<bool> IsReferencedAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken) =>
        (await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken)).Any(reference => reference.Locations.Any());

    /// <summary>Whether code calls the extension members of a type, which it does without naming the type or its extension blocks.</summary>
    private static async Task<bool> AreExtensionsUsedAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
    {
        if (symbol is not INamedTypeSymbol type)
            return false;

        var extensions = type.GetMembers().Where(member => type.IsExtension || member is IMethodSymbol { IsExtensionMethod: true })
            .Concat(type.GetTypeMembers().Where(block => block.IsExtension).SelectMany(block => block.GetMembers()));
        foreach (var extension in extensions)
        {
            if (await IsReferencedAsync(extension, solution, cancellationToken))
                return true;
        }

        return false;
    }

    // Generated code is not for people to clean up, so only symbols declared in code people wrote count.
    // Frameworks also find types by their members' attributes, such as test fixtures by their [Test] methods.
    private static bool IsCandidate(Solution solution, ISymbol symbol, bool includePublic) =>
        symbol is INamedTypeSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IFieldSymbol or IEventSymbol
        && symbol.Locations.Any(location => location.IsInSource && WorkspaceService.IsWrittenCode(solution, location.SourceTree))
        && !symbol.IsImplicitlyDeclared
        && !symbol.IsOverride
        && symbol.GetAttributes().IsEmpty
        && (symbol is not INamedTypeSymbol type || type.GetMembers().All(member => member.GetAttributes().IsEmpty))
        && !ImplementsInterface(symbol)
        && (includePublic || !IsVisibleOutside(symbol));

    private static bool ImplementsInterface(ISymbol symbol) =>
        symbol is IMethodSymbol { ExplicitInterfaceImplementations.IsEmpty: false } or IPropertySymbol { ExplicitInterfaceImplementations.IsEmpty: false }
        || symbol.ContainingType?.AllInterfaces.SelectMany(type => type.GetMembers())
            .Any(member => SymbolEqualityComparer.Default.Equals(symbol.ContainingType.FindImplementationForInterfaceMember(member), symbol)) == true;

    private static bool IsVisibleOutside(ISymbol symbol)
    {
        for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                return false;
        }

        return true;
    }
}
