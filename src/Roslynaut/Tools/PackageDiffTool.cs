using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using NuGet.Frameworks;
using Roslynaut.Caching;

namespace Roslynaut.Tools;

/// <param name="From">The earlier version.</param>
/// <param name="To">The later version.</param>
/// <param name="Members">What the name matches in either version: one entry for a type, and one per overload of a method.</param>
public sealed record PackageDiff(string Id, PackageDiffSide From, PackageDiffSide To, IReadOnlyList<MemberDiff> Members);

/// <param name="Framework">The package's framework whose assemblies were compared: the nearest to the target framework.</param>
/// <param name="Dependencies">The packages this version depends on there, as "Id (>= 1.0.0)".</param>
public sealed record PackageDiffSide(string Version, string Framework, IReadOnlyList<string> Dependencies);

/// <param name="Member">Cecil's full name of the type or member; in the later version, if its signature changed.</param>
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

public sealed class PackageDiffTool(NuGetService nuget, AssemblyLoader assemblies, PdbService pdbs, ICache persistent) : IMcpTool
{
    public Delegate Handler => DiffPackageAsync;

    [McpServerTool(Name = "package_diff", ReadOnly = true)]
    [Description("Shows how a type or member differs between two versions of a NuGet package, which the project need not reference: the unified "
        + "diff of its decompiled code per overload, or that it is the same, added or removed; and what each version depends on. Tells why behaviour "
        + "changed with an upgrade. A member's diff leaves out the methods it calls: pass the type to see all of its code. Downloads both versions, and "
        + "what they depend on, into the global packages folder. package_upgrade_check tells what an upgrade breaks at compile time.")]
    private async Task<PackageDiff> DiffPackageAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description(NuGetService.PackageId)] string id,
        [Description("The earlier version, e.g. '12.0.1'.")] string from,
        [Description("The type or member, named as for decompile, e.g. 'JsonConvert.SerializeObject'; a method name compares all its overloads.")] string name,
        [Description("The later version, e.g. '13.0.3'; the latest stable one by default.")] string? to = null,
        [Description(NuGetService.TargetFramework)] string? targetFramework = null,
        CancellationToken cancellationToken = default) =>
        await DiffAsync(nuget, assemblies, pdbs, projectPath, id, from, to, name, await nuget.TargetFrameworksAsync(projectPath, targetFramework), persistent, cancellationToken);

    internal static async Task<PackageDiff> DiffAsync(
        NuGetService nuget, AssemblyLoader assemblies, PdbService pdbs, string projectPath, string id, string from, string? to, string name,
        IReadOnlyList<NuGetFramework> frameworks, ICache? cache, CancellationToken cancellationToken)
    {
        var before = await nuget.CodeOfAsync(projectPath, id, from, frameworks, cancellationToken);
        var after = await nuget.CodeOfAsync(projectPath, id, to, frameworks, cancellationToken);
        var (old, current) = (DecompileTool.AssembliesWith(assemblies, before, name), DecompileTool.AssembliesWith(assemblies, after, name));
        if (old.Count == 0 && current.Count == 0)
            throw DecompileTool.NotFound(name, after);

        // With the PDB of one version only, every local variable would have another name in the other.
        var (oldPdbs, currentPdbs) = (await DecompileTool.PdbsOfAsync(pdbs, old, cancellationToken), await DecompileTool.PdbsOfAsync(pdbs, current, cancellationToken));
        if (oldPdbs.Concat(currentPdbs).Contains(null))
            (oldPdbs, currentPdbs) = ([.. oldPdbs.Select(_ => (Pdb?)null)], [.. currentPdbs.Select(_ => (Pdb?)null)]);

        var removed = DecompileTool.DecompilePackage(old, name, await nuget.DependencyAssembliesAsync(projectPath, before, cancellationToken), oldPdbs, lowered: false, cache);
        var added = DecompileTool.DecompilePackage(current, name, await nuget.DependencyAssembliesAsync(projectPath, after, cancellationToken), currentPdbs, lowered: false, cache);

        var members = new List<MemberDiff>();
        foreach (var (first, second) in Pair(removed, added))
        {
            members.Add((first, second) switch
            {
                (null, { } only) => new(only.Member, MemberChange.Added, only.Code),
                ({ } only, null) => new(only.Member, MemberChange.Removed, only.Code),
                _ when first!.Code == second!.Code => new(second.Member, MemberChange.Same, null),
                _ => new(second!.Member, MemberChange.Changed, await DiffTextAsync(first!.Code, second.Code, cancellationToken)),
            });
        }

        return new(before.Package.Id, SideOf(before), SideOf(after), members);
    }

    /// <summary>
    /// The members of two versions that are the same one: by full name, and else by name alone where each version has one left over, as when a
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

    private static PackageDiffSide SideOf(NuGetService.PackageCode code) => new(
        code.Package.Version.ToNormalizedString(), code.Framework.GetShortFolderName(), [.. code.Dependencies.Select(NuGetService.Describe)]);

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