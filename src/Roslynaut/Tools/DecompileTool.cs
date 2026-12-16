using System.ComponentModel;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Metadata;
using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Roslynaut.Caching;

namespace Roslynaut.Tools;

/// <param name="Member">Cecil's full name of the type or member.</param>
/// <param name="Code">The decompiled C#, or a comment saying why there is none.</param>
public sealed record DecompiledMember(string Member, string Code);

public sealed class DecompileTool(
    WorkspaceService workspace, AssemblyLoader assemblies, NuGetService nuget, PdbService pdbs, ResultCache cache, ICache persistent) : IMcpTool
{
    public Delegate Handler => DecompileAsync;

    [McpServerTool(Name = "decompile", ReadOnly = true)]
    [Description("Decompiles types or members of any .NET assembly to C# with ILSpy's decompiler, such as a dependency without source: by "
        + "assemblyPath and name, by projectPath and the symbol path of a referenced assembly's or the solution's symbol, or by projectPath, "
        + "package and name in any version of a NuGet package, referenced or not (package_diff compares two). A type comes out whole, with its "
        + "nested types. "
        + "This shows what the assembly really contains: code from source generators, members the compiler synthesizes and code IL weavers add. "
        + "Local variables keep their names if a PDB is at hand. For the original source with comments, use assembly_sources or symbol_source. "
        + "With lowered, it shows the C# the compiler lowered the code to instead: lambdas as closure classes, async and iterator methods as "
        + "state machines (with their generated types), foreach, using, lock and string interpolation spelled out: where hidden allocations, "
        + "boxing and captures come from. Paged.")]
    private async Task<PagedResult<DecompiledMember>> DecompileAsync(
        [Description("Path to the .dll or .exe; or leave this out and give projectPath with symbol or package.")] string? assemblyPath = null,
        [Description("With assemblyPath or package: the type or member name, optionally partially qualified, e.g. 'System.Linq.Enumerable', 'Dictionary.TryGetValue' "
            + "or 'Outer.Nested'; or a documentation ID such as 'M:Ns.Type.Method(System.Int32)'. A method name returns all its overloads. "
            + "A generic arity, as in 'List`1' or 'List<T>', must match; without one, any arity does.")] string? name = null,
        [Description("With symbol or package, instead of assemblyPath: the .sln, .slnx or .csproj whose code and references the symbol path "
            + "searches, or whose package sources and target frameworks the package is for.")] string? projectPath = null,
        [Description("Instead of assemblyPath and name: the type or member by symbol path, such as 'JsonConvert.SerializeObject' or 'List<T>.Add', "
            + "of an assembly the project references, read from its file, or of the solution, compiled from current source.")] string? symbol = null,
        [Description("Show the lowered code, as the compiler emits it, with the compiler-generated types of a method's lambdas and state machines; "
            + "by assemblyPath, build the project first to see its current source this way.")] bool lowered = false,
        [Description("Instead of assemblyPath or symbol: the NuGet package to take name from, as 'Id@Version', or just 'Id' for the latest stable "
            + "version, e.g. 'Newtonsoft.Json@13.0.3'. Downloads it, and what it depends on, into the global packages folder.")] string? package = null,
        [Description(NuGetService.TargetFramework)] string? targetFramework = null,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = IlDisassembler.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        if (package is not null)
        {
            if (projectPath is null || name is null || assemblyPath is not null || symbol is not null)
                throw new McpException("Pass projectPath and name with package, and no assemblyPath or symbol.");

            var (id, version) = NuGetService.Parse(package);
            var code = await nuget.CodeOfAsync(projectPath, id, version, await nuget.TargetFrameworksAsync(projectPath, targetFramework), cancellationToken);
            var found = AssembliesWith(assemblies, code, name);
            if (found.Count == 0)
                throw NotFound(name, code);
            return await cache.GetPageAsync<DecompiledMember>(found[0].Module, $"decompile|{code.Package}|{code.Target}|{name}|{lowered}", page, pageSize,
                async () => DecompilePackage(found, name, await nuget.DependencyAssembliesAsync(projectPath, code, cancellationToken),
                    await PdbsOfAsync(pdbs, found, cancellationToken), lowered, persistent));
        }

        if (symbol is not null)
        {
            var solution = (await workspace.GetAsync(projectPath ?? throw new McpException("Pass projectPath with symbol."))).Solution;
            return await cache.GetPageAsync(solution, $"decompile|{symbol}|{lowered}", page, pageSize,
                () => DecompileSymbolAsync(solution, assemblies, pdbs, symbol, lowered, persistent, cancellationToken));
        }

        if (assemblyPath is null || name is null)
            throw new McpException("Pass assemblyPath and name, projectPath and symbol, or projectPath, package and name.");

        var assembly = assemblies.Read(assemblyPath);
        return await cache.GetPageAsync(assembly, $"decompile|{name}|{lowered}", page, pageSize,
            () => Task.Run<IEnumerable<DecompiledMember>>(() => Decompile(assembly, [name], pdbs.FindPdb(assembly.Path.Value), lowered, persistent)));
    }

    /// <summary>
    /// Decompiles the symbols a path names: a referenced assembly's from its file with code, with its PDB if at hand; the solution's compiled
    /// from current source (<see cref="SymbolAssemblies.FindAsync"/>).
    /// </summary>
    internal static async Task<IEnumerable<DecompiledMember>> DecompileSymbolAsync(
        Solution solution, AssemblyLoader assemblies, PdbService pdbs, string path, bool lowered, ICache? cache, CancellationToken cancellationToken)
    {
        var symbols = await SymbolTree.ResolveAsync(solution, path, cancellationToken);
        var members = new List<DecompiledMember>();
        foreach (var (assembly, ids) in await SymbolAssemblies.FindAsync(solution, assemblies, symbols, null, optimize: false, cancellationToken))
            members.AddRange(await Task.Run(() => Decompile(assembly, ids, assembly.Compiled ? null : pdbs.FindPdb(assembly.Path.Value), lowered, cache), cancellationToken));
        return members.Count > 0 ? members : throw new McpException($"'{path}' has no code to decompile: pick a type or a member.");
    }

    /// <summary>The assemblies of a package that have a type or member of that name; none if it is not in the package.</summary>
    internal static List<LoadedAssembly> AssembliesWith(AssemblyLoader assemblies, NuGetService.PackageCode code, string name) =>
        [.. code.Paths.Select(assemblies.Read).Where(assembly =>
        {
            lock (assembly.Module)
                return IlDisassembler.MatchingMembers(assembly.Module, [name]).Count > 0;
        })];

    internal static McpException NotFound(string name, NuGetService.PackageCode code) => new(
        $"No type or member matches {name} in {code.Package.Id} {code.Package.Version} ({code.Framework.GetShortFolderName()}: {string.Join(", ", code.Paths.Select(Path.GetFileName))})."
        + NuGetService.DependencyHint(code.Dependencies));

    /// <summary>
    /// The PDB of each assembly, for the names of its local variables; downloaded if need be, as packages seldom hold theirs. Null where there
    /// is none, or no symbol server answers.
    /// </summary>
    internal static async Task<IReadOnlyList<Pdb?>> PdbsOfAsync(PdbService pdbs, IReadOnlyList<LoadedAssembly> found, CancellationToken cancellationToken) =>
        await Task.WhenAll(found.Select(async assembly =>
        {
            try
            {
                return await pdbs.FindPdbAsync(assembly.Path.Value, download: true, cancellationToken);
            }
            catch (McpException)
            {
                return null;
            }
        }));

    /// <param name="found">The package's assemblies with the name (<see cref="AssembliesWith"/>).</param>
    /// <param name="dependencies">The assemblies of the packages it depends on, whose types its code uses.</param>
    /// <param name="symbols">The PDB of each of the assemblies, if any.</param>
    internal static List<DecompiledMember> DecompilePackage(
        IReadOnlyList<LoadedAssembly> found, string name, IReadOnlyDictionary<string, string> dependencies, IReadOnlyList<Pdb?> symbols, bool lowered, ICache? cache) =>
        [.. found.Zip(symbols).SelectMany(assembly => Decompile(assembly.First with { Dependencies = new(dependencies) }, [name], assembly.Second, lowered, cache))];

    /// <param name="lowered">Decompiles without rebuilding what the compiler lowered, and adds the generated types a method's code lives in.</param>
    /// <param name="cache">
    /// Keeps the result by <see cref="AssemblyLoader.ContentKey"/>, which covers the references resolved next to the assembly and its
    /// dependencies, whether it has a PDB (one only matches its assembly), and the arguments.
    /// </param>
    internal static List<DecompiledMember> Decompile(LoadedAssembly assembly, IReadOnlyCollection<string> names, Pdb? pdb = null, bool lowered = false, ICache? cache = null) =>
        cache is null
            ? DecompileUncached(assembly, names, pdb, lowered)
            : cache.GetOrAdd($"decompile|{AssemblyLoader.ContentKey(assembly)}|{pdb is not null}|{lowered}|{string.Join('|', names)}",
                () => DecompileUncached(assembly, names, pdb, lowered));

    private static List<DecompiledMember> DecompileUncached(LoadedAssembly assembly, IReadOnlyCollection<string> names, Pdb? pdb, bool lowered)
    {
        List<(string Name, int Token)> members;
        lock (assembly.Module)
        {
            var found = IlDisassembler.FindMembers(assembly.Module, names).ToList();
            members = [.. found.Select(member => (member.FullName, member.MetadataToken.ToInt32()))];
            if (lowered)
                members.AddRange(found.OfType<Mono.Cecil.MethodDefinition>().SelectMany(GeneratedTypesOf).Distinct().Select(type => (type.FullName, type.MetadataToken.ToInt32())));
        }

        // From bytes, so the file stays unlocked. References resolve next to it, from the packages its .deps.json lists, or from installed
        // frameworks, read whole into memory too: by default the resolver keeps them open, and a build cannot write a referenced project's output.
        var path = assembly.Path.Value;
        using var file = new ICSharpCode.Decompiler.Metadata.PEFile(path, new MemoryStream(File.ReadAllBytes(path)));
        var resolver = new UniversalAssemblyResolver(path, throwOnError: false, file.DetectTargetFrameworkId(), streamOptions: PEStreamOptions.PrefetchEntireImage);
        // A package's assembly in the NuGet cache has neither its dependencies beside it nor a .deps.json. Without them, ILSpy does not know
        // the types its code uses: it spells out pattern matching and casts, and names locals val3.
        foreach (var directory in assembly.Dependencies.Value.Values.Select(Path.GetDirectoryName).Distinct())
            resolver.AddSearchDirectory(directory);
        var settings = lowered
            ? new DecompilerSettings
            {
                AnonymousMethods = false, AsyncAwait = false, YieldReturn = false, LocalFunctions = false, ExpressionTrees = false, LockStatement = false,
                UsingStatement = false, ForEachStatement = false, StringInterpolation = false, SwitchStatementOnString = false, AutomaticProperties = false,
                AutomaticEvents = false, NullPropagation = false, ShowXmlDocumentation = false,
            }
            : new DecompilerSettings();
        var decompiler = new CSharpDecompiler(file, resolver, settings)
        {
            DebugInfoProvider = pdb is null ? null : new DebugInfo(pdb),
        };
        return [.. members.Select(member => new DecompiledMember(member.Name, Decompile(decompiler, member.Token)))];
    }

    /// <summary>
    /// The compiler-generated nested types a method's code lives in: its state machine, as &lt;Method&gt;d__4, and the closure classes of the
    /// type's lambdas, &lt;&gt;c and &lt;&gt;c__DisplayClass, which the method's IL names.
    /// </summary>
    private static IEnumerable<Mono.Cecil.TypeDefinition> GeneratedTypesOf(Mono.Cecil.MethodDefinition method)
    {
        var named = method.Body?.Instructions.Select(instruction => instruction.Operand switch
        {
            Mono.Cecil.MemberReference member => member.DeclaringType?.Resolve(),
            _ => null,
        }).OfType<Mono.Cecil.TypeDefinition>().ToHashSet() ?? [];
        return method.DeclaringType.NestedTypes.Where(nested => nested.Name.StartsWith('<')
            && (nested.Name.StartsWith($"<{method.Name}>", StringComparison.Ordinal) || named.Contains(nested)));
    }

    private static string Decompile(CSharpDecompiler decompiler, int token)
    {
        try
        {
            return decompiler.DecompileAsString(MetadataTokens.EntityHandle(token));
        }
        catch (Exception e)
        {
            return $"// Not decompiled: {e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>Gives ILSpy the names of local variables, and sequence points, from a PDB.</summary>
    private sealed class DebugInfo(Pdb pdb) : IDebugInfoProvider
    {
        public string Description => $"PDB {pdb.Location}";

        public string SourceFileName => pdb.Location;

        public IList<ICSharpCode.Decompiler.DebugInfo.SequencePoint> GetSequencePoints(MethodDefinitionHandle method)
        {
            var points = pdb.SequencePoints(MetadataTokens.GetToken(method)).Select(point => new ICSharpCode.Decompiler.DebugInfo.SequencePoint
            {
                Offset = point.Offset,
                EndOffset = point.Offset + 1,
                StartLine = point.StartLine,
                StartColumn = point.StartColumn,
                EndLine = point.EndLine,
                EndColumn = point.EndColumn,
                DocumentUrl = point.Document.IsNil ? "" : pdb.NameOf(point.Document),
            }).ToList();

            // A point ends where the next starts, as ILSpy's own provider has it.
            for (var i = 0; i < points.Count - 1; i++)
                points[i].EndOffset = points[i + 1].Offset;
            return points;
        }

        public IList<Variable> GetVariables(MethodDefinitionHandle method) => [.. pdb.LocalsOf(method).Select(local => new Variable(local.Index, local.Name))];

        public bool TryGetName(MethodDefinitionHandle method, int index, out string name)
        {
            name = pdb.LocalsOf(method).FirstOrDefault(local => local.Index == index).Name;
            return name is not null;
        }

        public bool TryGetExtraTypeInfo(MethodDefinitionHandle method, int index, out PdbExtraTypeInfo extraTypeInfo)
        {
            extraTypeInfo = default;
            return false;
        }
    }
}
