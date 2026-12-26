using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Roslynaut.Caching;

namespace Roslynaut.Tools;

/// <param name="From">The earlier build.</param>
/// <param name="To">The later build.</param>
/// <param name="Members">What the name matches in either: one entry for a type, and one per overload of a method.</param>
public sealed record AssemblyDiff(DiffedAssembly From, DiffedAssembly To, IReadOnlyList<MemberDiff> Members);

/// <param name="Assembly">The path of the file, or the package as 'Id@Version'.</param>
/// <param name="Framework">The package's framework whose assemblies were compared, the nearest to the target framework; null for a file.</param>
/// <param name="Dependencies">The packages this version of the package depends on there, as "Id (>= 1.0.0)"; none for a file.</param>
public sealed record DiffedAssembly(string Assembly, string? Framework, IReadOnlyList<string> Dependencies)
{
    internal static DiffedAssembly Of(AssemblySource source) => new(
        source.Name, source.Package?.Framework.GetShortFolderName(), [.. (source.Package?.Dependencies ?? []).Select(NuGetService.Describe)]);
}

/// <param name="Member">Cecil's full name of the type or member; in the later build, if its signature changed.</param>
/// <param name="Diff">The unified diff of the decompiled C# if it changed; the code itself if it was added or removed; null if it is the same.</param>
public sealed record MemberDiff(string Member, MemberChange Change, string? Diff);

[JsonConverter(typeof(JsonStringEnumConverter<MemberChange>))]
public enum MemberChange
{
    Same,
    Changed,
    Added,
    Removed,
}

public sealed class AssemblyDiffTool(AssemblyFinder finder, PdbService pdbs, ICache persistent) : IMcpTool
{
    public Delegate Handler => DiffAssembliesAsync;

    [McpServerTool(Name = "assembly_diff", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Shows how a type or member differs between two builds of an assembly, such as two versions of a NuGet package, referenced or not, or "
        + "a release and a local build: the unified diff of its decompiled code per overload, or that it is the same, added or removed; and what each "
        + "version of a package depends on. Tells why behaviour changed with an upgrade. A member's diff leaves out the methods it calls: pass the type "
        + "to see all of its code. Compare builds of the same configuration, as Debug code differs from Release. package_upgrade_check tells what an "
        + "upgrade breaks at compile time, and api_diff what current source changed in a public API.")]
    private async Task<AssemblyDiff> DiffAssembliesAsync(
        [Description("The earlier build: the path of a .dll or .exe; or a NuGet package as 'Id@Version', e.g. 'Newtonsoft.Json@12.0.1'.")] string from,
        [Description("The later build, as from; a package's 'Id' alone is its latest stable version.")] string to,
        [Description("The type or member, named as for decompile, e.g. 'JsonConvert.SerializeObject'; a method name compares all its overloads.")] string name,
        [Description(AssemblyFinder.Project)] string? projectPath = null,
        [Description(AssemblyFinder.TargetFramework)] string? targetFramework = null,
        CancellationToken cancellationToken = default) =>
        await DiffAsync(finder, pdbs, from, to, name, projectPath, targetFramework, persistent, cancellationToken);

    internal static async Task<AssemblyDiff> DiffAsync(
        AssemblyFinder finder, PdbService pdbs, string from, string to, string name, string? projectPath, string? targetFramework, ICache? cache,
        CancellationToken cancellationToken)
    {
        var before = await finder.OpenAsync(from, projectPath, targetFramework, cancellationToken);
        var after = await finder.OpenAsync(to, projectPath, targetFramework, cancellationToken);
        var (old, current) = (before.With(name), after.With(name));
        if (old.Count == 0 && current.Count == 0)
            throw after.NotFound(name);

        // With the PDB of one build only, every local variable would have another name in the other.
        var (oldPdbs, currentPdbs) = (await DecompileTool.PdbsOfAsync(pdbs, before, old, cancellationToken), await DecompileTool.PdbsOfAsync(pdbs, after, current, cancellationToken));
        if (oldPdbs.Concat(currentPdbs).Contains(null))
            (oldPdbs, currentPdbs) = ([.. oldPdbs.Select(_ => (Pdb?)null)], [.. currentPdbs.Select(_ => (Pdb?)null)]);

        old = await finder.WithDependenciesAsync(before, old, projectPath, cancellationToken);
        current = await finder.WithDependenciesAsync(after, current, projectPath, cancellationToken);
        var members = new List<MemberDiff>();
        foreach (var (first, second) in Pair(
            await DecompileTool.DecompileAllAsync(old, name, oldPdbs, lowered: false, cache, cancellationToken),
            await DecompileTool.DecompileAllAsync(current, name, currentPdbs, lowered: false, cache, cancellationToken)))
        {
            members.Add((first, second) switch
            {
                (null, { } only) => new(only.Member, MemberChange.Added, only.Code),
                ({ } only, null) => new(only.Member, MemberChange.Removed, only.Code),
                _ when first!.Code == second!.Code => new(second.Member, MemberChange.Same, null),
                _ => new(second!.Member, MemberChange.Changed, await DiffTextAsync(first!.Code, second.Code, cancellationToken)),
            });
        }

        return new(DiffedAssembly.Of(before), DiffedAssembly.Of(after), members);
    }

    /// <summary>
    /// The members of two builds that are the same one: by full name, and else by name alone where each build has one left over, as when a
    /// parameter was added. A member without a counterpart is paired with null.
    /// </summary>
    internal static IEnumerable<(DecompiledMember? Before, DecompiledMember? After)> Pair(IReadOnlyList<DecompiledMember> before, IReadOnlyList<DecompiledMember> after)
    {
        var (removed, added) = (before.ExceptBy(after.Select(member => member.Member), member => member.Member).ToList(),
            after.ExceptBy(before.Select(member => member.Member), member => member.Member).ToList());
        foreach (var member in after)
        {
            if (!added.Contains(member))
            {
                yield return (before.First(other => other.Member == member.Member), member);
                continue;
            }

            var name = NameOf(member);
            var counterpart = added.Count(other => NameOf(other) == name) == 1 && removed.Where(other => NameOf(other) == name).ToList() is [var only] ? only : null;
            yield return (counterpart, member);
            if (counterpart is not null)
                removed.Remove(counterpart);
        }

        foreach (var member in removed)
            yield return (member, null);
    }

    /// <summary>Type::Method of Cecil's "System.Void Ns.Type::Method(System.Int32)", without its signature; a type's whole name.</summary>
    private static string NameOf(DecompiledMember member)
    {
        var separator = member.Member.IndexOf("::", StringComparison.Ordinal);
        if (separator < 0)
            return member.Member;

        var start = member.Member.LastIndexOf(' ', separator) + 1;
        var end = member.Member.IndexOf('(', separator);
        return end < 0 ? member.Member[start..] : member.Member[start..end];
    }

    /// <summary>The hunks of the unified diff of two texts.</summary>
    private static async Task<string> DiffTextAsync(string before, string after, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("roslynaut-diff-");
        try
        {
            var (first, second) = (Path.Combine(directory.FullName, "before.cs"), Path.Combine(directory.FullName, "after.cs"));
            await File.WriteAllTextAsync(first, before.ReplaceLineEndings("\n"), cancellationToken);
            await File.WriteAllTextAsync(second, after.ReplaceLineEndings("\n"), cancellationToken);
            var diff = await VerifyPendingTool.DiffFilesAsync(first, second, cancellationToken);

            // What comes before the first hunk names the temporary files.
            return diff.IndexOf("@@", StringComparison.Ordinal) is >= 0 and var hunks ? diff[hunks..] : diff;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
