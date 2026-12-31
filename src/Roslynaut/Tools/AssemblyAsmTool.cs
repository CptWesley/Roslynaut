using System.ComponentModel;
using ModelContextProtocol.Server;
using Roslynaut.Caching;

namespace Roslynaut.Tools;

public sealed class AssemblyAsmTool(AssemblyFinder finder, ResultCache cache, ICache persistent) : IMcpTool
{
    public Delegate Handler => GetAsmAsync;

    [McpServerTool(Name = "assembly_asm", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Disassembles the native code the JIT generates for types or methods of any .NET assembly, such as a build output or a NuGet package. "
        + JitDisassembler.ResultDescription)]
    private async Task<PagedResult<MethodAsm>> GetAsmAsync(
        [Description(AssemblyFinder.Assembly)] string assembly,
        [Description(IlDisassembler.Name)] string name,
        [Description(AssemblyFinder.Project)] string? projectPath = null,
        [Description(AssemblyFinder.TargetFramework)] string? targetFramework = null,
        [Description(ToolDefaults.Page)] int page = 0,
        [Description(ToolDefaults.PageSize)] int pageSize = IlDisassembler.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        var (source, found) = await finder.FindAsync(assembly, name, projectPath, targetFramework, dependencies: true, cancellationToken);
        return await cache.GetPageAsync(found[0].Module, $"assembly_asm|{source.Name}|{source.Package?.Target}|{name}", page, pageSize,
            () => Task.Run<IEnumerable<MethodAsm>>(() => [.. found.SelectMany(file => JitDisassembler.Disassemble(file, [name], cache: persistent))]));
    }
}
