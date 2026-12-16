using ModelContextProtocol;
using NuGet.Frameworks;

namespace Roslynaut.Tools;

/// <summary>What an argument that names an assembly stands for.</summary>
/// <param name="Assemblies">The file, or every assembly with code a package has for the target framework.</param>
/// <param name="Package">The package they are from; null for a file.</param>
public sealed record AssemblySource(IReadOnlyList<LoadedAssembly> Assemblies, NuGetService.PackageCode? Package)
{
    /// <summary>As the argument that names it: the path of the file, or 'Id@Version'.</summary>
    public string Name => Package is null ? Assemblies[0].Path.Value : $"{Package.Package.Id}@{Package.Package.Version.ToNormalizedString()}";

    /// <summary>The assemblies that have a type or member of that name.</summary>
    public IReadOnlyList<LoadedAssembly> With(string name) =>
        [.. Assemblies.Where(assembly =>
        {
            lock (assembly.Module)
                return IlDisassembler.MatchingMembers(assembly.Module, [name]).Count > 0;
        })];

    /// <summary>The error for a name that none of the assemblies has.</summary>
    public McpException NotFound(string name) => new($"No type or member matches {name} in {Name}"
        + (Package is null ? "." : $" ({Package.Framework.GetShortFolderName()}: {string.Join(", ", Package.Paths.Select(Path.GetFileName))})." + NuGetService.DependencyHint(Package.Dependencies)));
}

/// <summary>
/// Finds the assemblies that tools take as one argument: the path of a file, or a NuGet package in any version, whether a project references
/// it or not.
/// </summary>
public sealed class AssemblyFinder(AssemblyLoader assemblies, NuGetService nuget)
{
    public const string Assembly = "Path to the .dll or .exe; or a NuGet package, referenced or not, as 'Id@Version', e.g. 'Newtonsoft.Json@13.0.3', or "
        + "'Id' for its latest stable version: give projectPath with it.";

    public const string AssemblyOrSymbol = Assembly + " Or leave this out and give projectPath and symbol.";

    public const string Project = "With a package: the .sln, .slnx or .csproj whose package sources and target frameworks it is picked for.";

    public const string ProjectOrSymbol = "With symbol, the .sln, .slnx or .csproj whose code and references the symbol path searches; with a package, "
        + "the one whose package sources and target frameworks it is picked for.";

    public const string TargetFramework = "With a package: the target framework to pick for, e.g. 'net8.0'; by default those of projectPath.";

    /// <summary>
    /// Whether an argument names a file rather than a package. Told from its form, so a mistyped path fails as one instead of being looked up on
    /// the package sources: package ids have no directory separators, and none ends in .dll or .exe without its version.
    /// </summary>
    internal static bool IsPath(string assembly) =>
        assembly.AsSpan().IndexOfAny('/', '\\') >= 0 || Path.GetExtension(assembly).ToLowerInvariant() is ".dll" or ".exe" || File.Exists(assembly);

    public async Task<AssemblySource> OpenAsync(string assembly, string? projectPath, string? targetFramework, CancellationToken cancellationToken)
    {
        if (IsPath(assembly))
            return new([assemblies.Read(assembly)], null);
        if (projectPath is null)
            throw new McpException($"{assembly} is not the path of a .dll or .exe, so it names a NuGet package: pass projectPath with it, for its package sources and target framework.");

        return await OpenAsync(assembly, projectPath, await nuget.TargetFrameworksAsync(projectPath, targetFramework), cancellationToken);
    }

    /// <param name="frameworks">The target frameworks to pick a package's assemblies for, the first it has some for.</param>
    internal async Task<AssemblySource> OpenAsync(string assembly, string projectPath, IReadOnlyList<NuGetFramework> frameworks, CancellationToken cancellationToken)
    {
        if (IsPath(assembly))
            return new([assemblies.Read(assembly)], null);

        var (id, version) = NuGetService.Parse(assembly);
        var package = await nuget.CodeOfAsync(projectPath, id, version, frameworks, cancellationToken);
        return new([.. package.Paths.Select(assemblies.Read)], package);
    }

    /// <summary>
    /// The assemblies that have a type or member of that name; throws if none of a package has it. A file comes back whether it has it or not,
    /// as reading the member tells more, such as the assembly its type is forwarded to.
    /// </summary>
    /// <param name="dependencies">Whether to give a package's assemblies those of the packages it depends on, see <see cref="WithDependenciesAsync"/>.</param>
    public async Task<(AssemblySource Source, IReadOnlyList<LoadedAssembly> Found)> FindAsync(
        string assembly, string name, string? projectPath, string? targetFramework, bool dependencies, CancellationToken cancellationToken)
    {
        var source = await OpenAsync(assembly, projectPath, targetFramework, cancellationToken);
        if (source.Package is null)
            return (source, source.Assemblies);

        var found = source.With(name);
        if (found.Count == 0)
            throw source.NotFound(name);
        return (source, dependencies ? await WithDependenciesAsync(source, found, projectPath!, cancellationToken) : found);
    }

    /// <summary>
    /// The assemblies with those of the packages their package depends on, downloading them first: a package's assembly has none of them beside
    /// it, and what decompiles or runs it needs the types its code uses. A file has them beside it, or a .deps.json that says where they are.
    /// </summary>
    internal async Task<IReadOnlyList<LoadedAssembly>> WithDependenciesAsync(
        AssemblySource source, IReadOnlyList<LoadedAssembly> found, string? projectPath, CancellationToken cancellationToken)
    {
        if (source.Package is null || found.Count == 0)
            return found;

        var dependencies = await nuget.DependencyAssembliesAsync(projectPath!, source.Package, cancellationToken);
        return [.. found.Select(assembly => assembly with { Dependencies = new(dependencies) })];
    }
}
