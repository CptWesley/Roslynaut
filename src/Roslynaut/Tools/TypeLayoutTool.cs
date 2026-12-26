using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Roslynaut.Caching;

namespace Roslynaut.Tools;

public sealed class TypeLayoutTool(WorkspaceService workspace, AssemblyLoader assemblies, ICache persistent) : IMcpTool
{
    public Delegate Handler => GetLayoutAsync;

    [McpServerTool(Name = "type_layout", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Shows where the runtime puts the fields of a class or struct declared in the solution, compiled from current source, or of a "
        + "referenced assembly, such as a package's: each field's offset, as the JIT's code addresses it (symbol_asm), and size, base types' fields "
        + "included; the padding between them; the size of an object or struct; and the 64-byte cache line each field starts in. Laid out by the "
        + ".NET the project or assembly is built for, as symbol_asm compiles with, without running any of its code.")]
    private async Task<TypeLayout> GetLayoutAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description("The class or struct, by symbol path. " + ToolDefaults.SymbolPath)] string symbol,
        [Description(SymbolAsmTool.TypeArguments + " Those left out are System.Object, as all reference types lay out alike.")] string[]? typeArguments = null,
        CancellationToken cancellationToken = default) =>
        await LayOutAsync((await workspace.GetAsync(projectPath)).Solution, assemblies, symbol, typeArguments ?? [], cancellationToken, persistent);

    internal static async Task<TypeLayout> LayOutAsync(
        Solution solution, AssemblyLoader assemblies, string path, IReadOnlyList<string> typeArguments, CancellationToken cancellationToken, ICache? cache = null)
    {
        // A referenced assembly's type lays out in a project that references it, which has its packages and the types of type arguments.
        if ((await SymbolTree.ResolveAsync(solution, path, cancellationToken)).OfType<INamedTypeSymbol>().FirstOrDefault() is not { } type
            || await ProjectOfAsync(solution, type.ContainingAssembly, cancellationToken) is not { } compilation)
            throw new McpException($"'{path}' is not a class or struct of the solution or of an assembly it references.");

        var parameters = SymbolAsmTool.ArgumentsOf(type).Count();
        if (typeArguments.Count > parameters)
            throw new McpException($"{type.ToDisplayString()} takes {parameters} type arguments, not {typeArguments.Count}.");

        var arguments = (await SymbolAsmTool.BindTypeArgumentsAsync(solution, type, typeArguments, cancellationToken))
            .Concat(Enumerable.Repeat(SymbolAsmTool.AssemblyQualifiedName(compilation.GetSpecialType(SpecialType.System_Object)), parameters - typeArguments.Count));
        var compiled = await assemblies.CompileAsync(compilation, optimize: true);
        return await Task.Run(() => JitDisassembler.LayOut(compiled, SymbolAsmTool.AssemblyQualifiedName(type, arguments), cache), cancellationToken);
    }

    /// <summary>The compilation of the project that declares an assembly, or else of the first that references it, as type arguments bind in.</summary>
    private static async Task<Compilation?> ProjectOfAsync(Solution solution, IAssemblySymbol assembly, CancellationToken cancellationToken)
    {
        if (solution.GetProject(assembly, cancellationToken) is { } project)
            return await WorkspaceService.CompilationAsBuiltAsync(project, cancellationToken);

        foreach (var referencing in solution.Projects)
        {
            if (await referencing.GetCompilationAsync(cancellationToken) is { } compilation && compilation.GetMetadataReference(assembly) is not null)
                return await WorkspaceService.CompilationAsBuiltAsync(referencing, cancellationToken);
        }

        return null;
    }
}
