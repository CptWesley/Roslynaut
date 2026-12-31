using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class AssemblyIlTool(AssemblyFinder finder, ResultCache cache) : IMcpTool
{
    public Delegate Handler => GetIlAsync;

    [McpServerTool(Name = "assembly_il", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Disassembles types or methods of any .NET assembly, such as a build output or a NuGet package, to IL. " + IlDisassembler.ResultDescription)]
    private async Task<PagedResult<MethodIL>> GetIlAsync(
        [Description(AssemblyFinder.Assembly)] string assembly,
        [Description(IlDisassembler.Name)] string name,
        [Description(AssemblyFinder.Project)] string? projectPath = null,
        [Description(AssemblyFinder.TargetFramework)] string? targetFramework = null,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = IlDisassembler.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var (source, found) = await finder.FindAsync(assembly, name, projectPath, targetFramework, dependencies: false, cancellationToken);
        return await cache.GetPageAsync(found[0].Module, $"assembly_il|{source.Name}|{name}", page, pageSize,
            () => Task.FromResult(found.SelectMany(file => IlDisassembler.Disassemble(file.Module, [name]))));
    }
}
