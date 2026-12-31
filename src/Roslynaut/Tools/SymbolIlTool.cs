using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class SymbolIlTool(WorkspaceService workspace, AssemblyLoader assemblies, ResultCache cache) : IMcpTool
{
    public Delegate Handler => GetIlAsync;

    [McpServerTool(Name = "symbol_il", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Compiles the declaring project from its current source and disassembles a type, method, property or event declared in it to IL; "
        + "one of a referenced assembly, such as a package's, from that assembly. " + IlDisassembler.ResultDescription)]
    private async Task<PagedResult<MethodIL>> GetIlAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description(ToolDefaults.SymbolPath)] string symbol,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = IlDisassembler.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var solution = (await workspace.GetAsync(projectPath)).Solution;
        return await cache.GetPageAsync(solution, $"symbol_il|{symbol}", page, pageSize,
            () => DisassembleAsync(solution, assemblies, symbol, cancellationToken));
    }

    internal static Task<IEnumerable<MethodIL>> DisassembleAsync(Solution solution, AssemblyLoader assemblies, string path, CancellationToken cancellationToken) =>
        DisassembleAsync(solution, assemblies, path, (assembly, ids) => IlDisassembler.Disassemble(assembly.Module, ids), optimize: false, cancellationToken);

    /// <summary>
    /// Resolves the symbol path, and disassembles the symbols with <paramref name="disassemble"/>: a project's compiled from current source, a
    /// referenced assembly's from its file (<see cref="SymbolAssemblies.FindAsync"/>).
    /// </summary>
    /// <param name="optimize">Compiles as a release build, see <see cref="AssemblyLoader.CompileAsync"/>.</param>
    internal static async Task<IEnumerable<T>> DisassembleAsync<T>(
        Solution solution, AssemblyLoader assemblies, string path, Func<LoadedAssembly, IReadOnlyCollection<string>, List<T>> disassemble, bool optimize,
        CancellationToken cancellationToken)
    {
        var symbols = await SymbolTree.ResolveAsync(solution, path, cancellationToken);
        List<T> methods = [.. (await SymbolAssemblies.FindAsync(solution, assemblies, symbols, MembersWithIL, optimize, cancellationToken))
            .SelectMany(found => disassemble(found.Assembly, found.Ids))];
        return methods.Count > 0 ? methods : throw new McpException($"'{path}' has no IL: pick a type, method, property or event.");
    }

    private static IEnumerable<ISymbol> MembersWithIL(ISymbol symbol)
    {
        ISymbol?[] members = symbol switch
        {
            // The members of an extension block compile to skeletons; their code goes into static methods of the class.
            INamedTypeSymbol { IsExtension: true } block => [.. block.GetMembers().OfType<IMethodSymbol>()],
            IMethodSymbol { AssociatedExtensionImplementation: { } implementation } => [implementation],
            // A local function or lambda compiles to a helper named after the member it is in, which comes with that member's IL.
            IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } local => [local.ContainingSymbol],
            INamedTypeSymbol or IMethodSymbol => [symbol],
            IPropertySymbol property => [property.GetMethod, property.SetMethod],
            IEventSymbol @event => [@event.AddMethod, @event.RemoveMethod],
            _ => [],
        };
        return members.OfType<ISymbol>().SelectMany(member => SymbolEqualityComparer.Default.Equals(member, symbol) ? [member] : MembersWithIL(member));
    }
}
