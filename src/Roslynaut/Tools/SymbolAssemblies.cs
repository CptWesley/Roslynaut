using Microsoft.CodeAnalysis;

namespace Roslynaut.Tools;

/// <summary>Where the code of symbols is, for the tools that read assemblies: IL, the JIT's code, layouts and decompiled C#.</summary>
internal static class SymbolAssemblies
{
    /// <summary>
    /// The assemblies with the code of symbols, each with the documentation IDs of the members to read, which name members the same way in
    /// Roslyn and Cecil: a project's compiled from current source, a referenced assembly's read from its file with code
    /// (<see cref="AssemblyLoader.ReadReferencedAsync"/>). Symbols without either, such as locals, have none.
    /// </summary>
    /// <param name="members">The members to read of a symbol, such as those with IL; the symbol itself without it.</param>
    /// <param name="optimize">Compiles a project as a release build, see <see cref="AssemblyLoader.CompileAsync"/>.</param>
    public static async Task<List<(LoadedAssembly Assembly, List<string> Ids)>> FindAsync(
        Solution solution, AssemblyLoader assemblies, IEnumerable<ISymbol> symbols, Func<ISymbol, IEnumerable<ISymbol>>? members, bool optimize,
        CancellationToken cancellationToken)
    {
        var found = new List<(LoadedAssembly Assembly, List<string> Ids)>();
        foreach (var group in symbols.GroupBy(symbol => symbol.ContainingAssembly, SymbolEqualityComparer.Default))
        {
            if (group.Key is not IAssemblySymbol assembly)
                continue;

            if (solution.GetProject(assembly, cancellationToken) is { } project)
            {
                if (IdsOf(group) is { Count: > 0 } ids)
                    Add(await assemblies.CompileAsync(await WorkspaceService.CompilationAsBuiltAsync(project, cancellationToken), optimize), ids);
                continue;
            }

            // Each on its own: a reference assembly's types can forward to several others, as System.Runtime's do.
            foreach (var symbol in group)
            {
                if (IdsOf([symbol]) is { Count: > 0 } ids && await assemblies.ReadReferencedAsync(solution, symbol, cancellationToken) is { } loaded)
                    Add(loaded, ids);
            }
        }

        return found;

        List<string> IdsOf(IEnumerable<ISymbol> of) =>
            [.. of.SelectMany(symbol => members?.Invoke(symbol) ?? [symbol]).Select(member => member.GetDocumentationCommentId()).OfType<string>().Distinct()];

        // The reads of a file share its module.
        void Add(LoadedAssembly assembly, List<string> ids)
        {
            if (found.FindIndex(entry => ReferenceEquals(entry.Assembly.Module, assembly.Module)) is var index and >= 0)
                found[index].Ids.AddRange(ids.Except(found[index].Ids));
            else
                found.Add((assembly, ids));
        }
    }
}
