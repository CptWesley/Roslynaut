using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class SymbolIlTool(WorkspaceService workspace, AssemblyLoader assemblies, ResultCache cache) : IMcpTool
{
    public Delegate Handler => GetIlAsync;

    [McpServerTool(Name = "symbol_il", ReadOnly = true)]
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
        DisassembleAsync(solution, assemblies, path, (assembly, ids) => IlDisassembler.Disassemble(assembly.Module, ids), optimize: false, referenced: true, cancellationToken);

    /// <summary>Resolves the symbol path, compiles the declaring projects, and disassembles the symbols with <paramref name="disassemble"/>.</summary>
    /// <param name="optimize">Compiles as a release build, see <see cref="AssemblyLoader.CompileAsync"/>.</param>
    /// <param name="referenced">
    /// Disassembles the symbols of referenced assemblies from their files, the implementations of reference assemblies: the lib\ assembly
    /// of a package, the framework's of the server's runtime. Without it, those are refused.
    /// </param>
    internal static async Task<IEnumerable<T>> DisassembleAsync<T>(
        Solution solution, AssemblyLoader assemblies, string path, Func<LoadedAssembly, IReadOnlyCollection<string>, List<T>> disassemble,
        bool optimize, bool referenced,
        CancellationToken cancellationToken)
    {
        var methods = new List<T>();
        var symbols = await SymbolTree.ResolveAsync(solution, path, cancellationToken);
        if (!referenced)
            SymbolTree.RequireSource(symbols);
        foreach (var group in symbols.GroupBy(symbol => symbol.ContainingAssembly, SymbolEqualityComparer.Default))
        {
            if (group.Key is not IAssemblySymbol assembly)
                continue;

            if (solution.GetProject(assembly, cancellationToken) is { } project)
            {
                // Documentation IDs identify members the same way in Roslyn and Cecil.
                var ids = IdsOf(group);
                if (ids.Count > 0)
                    methods.AddRange(disassemble(await assemblies.CompileAsync((await project.GetCompilationAsync(cancellationToken))!, optimize), ids));
            }
            else if (referenced && await AssemblyLoader.FindFileAsync(solution, assembly, cancellationToken) is { } file)
            {
                // A reference assembly's types can forward to several others, as System.Runtime's do.
                foreach (var defined in group.Where(symbol => (symbol as INamedTypeSymbol ?? symbol.ContainingType) is not null)
                    .GroupBy(symbol => assemblies.DefinerOf(file, symbol as INamedTypeSymbol ?? symbol.ContainingType)))
                {
                    if (IdsOf(defined) is { Count: > 0 } ids)
                        methods.AddRange(disassemble(assemblies.Read(defined.Key), ids));
                }
            }
        }

        return methods.Count > 0 ? methods : throw new McpException($"'{path}' has no IL: pick a type, method, property or event.");

        static List<string> IdsOf(IEnumerable<ISymbol> symbols) => [.. symbols.SelectMany(MembersWithIL).Select(member => member.GetDocumentationCommentId()).OfType<string>()];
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
