using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Roslynaut.Boards;
using Roslynaut.Caching;
using Roslynaut.Debugging;
using Roslynaut.Tools;

namespace Roslynaut;

public static class Program
{
    private static readonly string[] Agents = ["claude", "opencode", "codex", .. McpConfigInstall.Agents.Keys];

    public static async Task<int> Main(params string[] args)
    {
        // Before the services, as the agents run these on every read and grep.
        if (args is [ClaudeInstall.HookOption])
            return ClaudeInstall.Hook();
        if (args is [OpenCodeInstall.HookOption])
            return OpenCodeInstall.Hook();

        await using var services = Services();
        var server = services.GetRequiredService<McpServerService>();
        var names = server.Tools.Select(tool => tool.Tool.ProtocolTool.Name).ToArray();

        // A string, not the enum, which would take numbers too.
        var protocol = new Option<string>("--protocol") { Description = "The transport that carries MCP.", DefaultValueFactory = _ => "stdio" }
            .AcceptOnlyFromAmong("http", "sse", "stdio");
        var enable = new Option<string[]>("--enable-tools") { Description = "Serve only these tools.", HelpName = "tool", AllowMultipleArgumentsPerToken = true }
            .AcceptOnlyFromAmong(names);
        var disable = new Option<string[]>("--disable-tools")
        {
            Description = "Leave these tools out, also when --enable-tools names them.", HelpName = "tool", AllowMultipleArgumentsPerToken = true,
        }.AcceptOnlyFromAmong(names);
        var noInstructions = new Option<bool>("--no-instructions") { Description = "Leave out the server instructions, which tell agents which tool to use for what." };
        var toolDescriptionsOption = DescriptionsOption("--tool-descriptions", "The tools' descriptions");
        var fieldDescriptionsOption = DescriptionsOption("--field-descriptions", "The parameters' descriptions");
        var install = new Option<string>("--install")
        {
            Description =
                "Register the server with this agent for all projects, and exit. Claude Code also gets a hook, and OpenCode a plugin, that suggests "
                + "its tools when the agent reads or greps C# files.",
            HelpName = "agent",
        }.AcceptOnlyFromAmong(Agents);
        var noHooks = new Option<bool>("--no-hooks")
        {
            Description = "With --install, register the server alone: Claude Code gets no hooks and OpenCode no plugin, and those of an earlier installation are removed.",
        };
        var uninstall = new Option<string>("--uninstall")
        {
            Description = "Remove the server and its hook or plugin from this agent, as before uninstalling the tool, and exit.", HelpName = "agent",
        }.AcceptOnlyFromAmong(Agents);
        var root = new RootCommand("An MCP server that exposes Roslyn and MSBuild to agents.") { protocol, enable, disable, noInstructions, toolDescriptionsOption, fieldDescriptionsOption, install, noHooks, uninstall };
        root.SetAction(async parsed =>
        {
            var (installAgent, uninstallAgent) = (parsed.GetValue(install), parsed.GetValue(uninstall));
            var (only, without) = (parsed.GetValue(enable) ?? [], parsed.GetValue(disable) ?? []);
            var (toolDescriptions, fieldDescriptions) = (parsed.GetValue(toolDescriptionsOption)!, parsed.GetValue(fieldDescriptionsOption)!);
            var described = toolDescriptions == "full" && fieldDescriptions == "full";
            if (installAgent is not null || uninstallAgent is not null)
            {
                var (agent, uninstall) = (uninstallAgent ?? installAgent!, uninstallAgent is not null);
                // The agent starts the server with the same choice of tools and descriptions.
                string[] arguments =
                [
                    .. only is [] ? [] : (string[])["--enable-tools", .. only], .. without is [] ? [] : (string[])["--disable-tools", .. without],
                    .. toolDescriptions == "full" ? [] : (string[])[toolDescriptionsOption.Name, toolDescriptions],
                    .. fieldDescriptions == "full" ? [] : (string[])[fieldDescriptionsOption.Name, fieldDescriptions],
                ];
                var hooks = !parsed.GetValue(noHooks);
                if (agent == "claude")
                    ClaudeInstall.Run(uninstall, arguments, hooks);
                else if (agent == "opencode")
                    OpenCodeInstall.Run(uninstall, arguments, hooks);
                else if (agent == "codex")
                    CodexInstall.Run(uninstall, arguments);
                else
                    McpConfigInstall.Run(agent, uninstall, arguments);
                return;
            }

            var (toolMode, fieldMode) = (Enum.Parse<DescriptionMode>(toolDescriptions, ignoreCase: true), Enum.Parse<DescriptionMode>(fieldDescriptions, ignoreCase: true));
            var tools = new List<McpServerTool>();
            foreach (var (tool, unavailable) in server.Tools)
            {
                var name = tool.ProtocolTool.Name;
                if ((only is [] || only.Contains(name)) && !without.Contains(name))
                {
                    if (unavailable is null)
                        tools.Add(McpServerService.Described(tool, toolMode, fieldMode));
                    else
                        await Console.Error.WriteLineAsync($"Left out the tool {name}: {unavailable}");
                }
            }

            var instructions = parsed.GetValue(noInstructions) ? null
                : described ? McpServerService.Instructions
                : McpServerService.Instructions + McpServerService.ExplainInstructions;
            await server.StartAsync(Enum.Parse<McpProtocol>(parsed.GetValue(protocol)!, ignoreCase: true), tools, instructions);
        });

        // The host handles Ctrl+C and SIGTERM itself and shuts down gracefully; System.CommandLine would give up on it after 2 seconds.
        return await root.Parse(args).InvokeAsync(new() { ProcessTerminationTimeout = null });
    }

    // A string, not the enum, which would take numbers too.
    private static Option<string> DescriptionsOption(string name, string what) =>
        new Option<string>(name)
        {
            Description = $"{what} in the tools' schemas: full, short (the first sentence), caveman (terse, keeping identifiers and keywords) or "
                + "none, for less of agents' context; explain_tool gives them in full.",
            DefaultValueFactory = _ => "full",
        }.AcceptOnlyFromAmong("full", "short", "caveman", "none");

    private static IServiceCollection AddCache(this IServiceCollection services)
    {
        services.AddSingleton(_ => new InMemoryCache(256));
        services.AddSingleton(_ =>
        {
            var version = typeof(Program).Assembly.GetName().Version!.ToString(3);
            var path = Path.Combine(
                Path.GetTempPath(),
                "Roslynaut",
                "Cache",
                version,
                "cache.db");
            return new LiteDbCache(path);
        });
        return services.AddSingleton<ICache>(sp => new LayeredCache(sp.GetRequiredService<InMemoryCache>(), sp.GetRequiredService<LiteDbCache>()));
    }

    internal static ServiceProvider Services() =>
        new ServiceCollection()
            .AddSingleton(new JsonSerializerOptions(McpJsonUtilities.DefaultOptions) { MaxDepth = McpServerService.MaxJsonDepth })
            .AddSingleton<WorkspaceService>()
            .AddSingleton<ResultCache>()
            .AddCache()
            .AddSingleton<AssemblyLoader>()
            .AddSingleton<CodeActionService>()
            .AddSingleton<DebugService>()
            .AddSingleton<NuGetService>()
            .AddSingleton<AssemblyFinder>()
            .AddSingleton<PdbService>()
            .AddSingleton<PlatformDetector>()
            .AddSingleton<BoardService>()
            .AddSingleton<IMcpTool, ProjectInfoTool>()
            .AddSingleton<IMcpTool, WorkspaceSymbolsTool>()
            .AddSingleton<IMcpTool, DocumentSymbolsTool>()
            .AddSingleton<IMcpTool, ListSymbolsTool>()
            .AddSingleton<IMcpTool, FindSymbolsTool>()
            .AddSingleton<IMcpTool, DefinitionTool>()
            .AddSingleton<IMcpTool, ReferencesTool>()
            .AddSingleton<IMcpTool, SymbolSourceTool>()
            .AddSingleton<IMcpTool, ImplementationsTool>()
            .AddSingleton<IMcpTool, TypeHierarchyTool>()
            .AddSingleton<IMcpTool, CallersTool>()
            .AddSingleton<IMcpTool, CalleesTool>()
            .AddSingleton<IMcpTool, ExpressionInfoTool>()
            .AddSingleton<IMcpTool, DataFlowTool>()
            .AddSingleton<IMcpTool, UnusedSymbolsTool>()
            .AddSingleton<IMcpTool, GeneratedSourcesTool>()
            .AddSingleton<IMcpTool, DocumentHighlightTool>()
            .AddSingleton<IMcpTool, SignatureHelpTool>()
            .AddSingleton<IMcpTool, CompletionTool>()
            .AddSingleton<IMcpTool, InlayHintsTool>()
            .AddSingleton<IMcpTool, SyntaxTreeTool>()
            .AddSingleton<IMcpTool, CodeMetricsTool>()
            .AddSingleton<IMcpTool, SearchPatternTool>()
            .AddSingleton<IMcpTool, FindOperationsTool>()
            .AddSingleton<IMcpTool, EvaluateTool>()
            .AddSingleton<IMcpTool, DotnetProcessesTool>()
            .AddSingleton<IMcpTool, ProcessThreadsTool>()
            .AddSingleton<IMcpTool, ProcessHeapTool>()
            .AddSingleton<IMcpTool, ProcessObjectsTool>()
            .AddSingleton<IMcpTool, ProcessRootsTool>()
            .AddSingleton<IMcpTool, ProcessCpuTool>()
            .AddSingleton<IMcpTool, ProcessAllocationsTool>()
            .AddSingleton<IMcpTool, ProcessCallsTool>()
            .AddSingleton<IMcpTool, ProcessCountersTool>()
            .AddSingleton<IMcpTool, DebugStartTool>()
            .AddSingleton<IMcpTool, DebugAttachTool>()
            .AddSingleton<IMcpTool, DebugTestTool>()
            .AddSingleton<IMcpTool, DebugSetTool>()
            .AddSingleton<IMcpTool, DebugBreakpointsTool>()
            .AddSingleton<IMcpTool, DebugResumeTool>()
            .AddSingleton<IMcpTool, DebugInspectTool>()
            .AddSingleton<IMcpTool, DebugStopTool>()
            .AddSingleton<IMcpTool, RenameSymbolTool>()
            .AddSingleton<IMcpTool, CodeActionsTool>()
            .AddSingleton<IMcpTool, ApplyCodeActionTool>()
            .AddSingleton<IMcpTool, FixAllTool>()
            .AddSingleton<IMcpTool, FormatTool>()
            .AddSingleton<IMcpTool, OrganizeUsingsTool>()
            .AddSingleton<IMcpTool, ReplaceSymbolBodyTool>()
            .AddSingleton<IMcpTool, InsertBeforeSymbolTool>()
            .AddSingleton<IMcpTool, InsertAfterSymbolTool>()
            .AddSingleton<IMcpTool, SafeDeleteSymbolTool>()
            .AddSingleton<IMcpTool, PreviewEditTool>()
            .AddSingleton<IMcpTool, BuildTool>()
            .AddSingleton<IMcpTool, BuildProblemsTool>()
            .AddSingleton<IMcpTool, BuildIncrementalityTool>()
            .AddSingleton<IMcpTool, BuildFileOriginTool>()
            .AddSingleton<IMcpTool, BuildTargetWhyTool>()
            .AddSingleton<IMcpTool, BuildPropertyTraceTool>()
            .AddSingleton<IMcpTool, BuildLogSearchTool>()
            .AddSingleton<IMcpTool, BuildDiffTool>()
            .AddSingleton<IMcpTool, FindTestsTool>()
            .AddSingleton<IMcpTool, AffectedTestsTool>()
            .AddSingleton<IMcpTool, PublicApiTool>()
            .AddSingleton<IMcpTool, ApiDiffTool>()
            .AddSingleton<IMcpTool, NamespaceGraphTool>()
            .AddSingleton<IMcpTool, ChangeSignatureTool>()
            .AddSingleton<IMcpTool, ExtractInterfaceTool>()
            .AddSingleton<IMcpTool, MoveToNamespaceTool>()
            .AddSingleton<IMcpTool, RunTestsTool>()
            .AddSingleton<IMcpTool, MsBuildEvaluateTool>()
            .AddSingleton<IMcpTool, ProjectGraphTool>()
            .AddSingleton<IMcpTool, WorkspaceOptionsTool>()
            .AddSingleton<IMcpTool, MsBuildPropertyTraceTool>()
            .AddSingleton<IMcpTool, PackagesTool>()
            .AddSingleton<IMcpTool, PackageSearchTool>()
            .AddSingleton<IMcpTool, PackageInfoTool>()
            .AddSingleton<IMcpTool, PackageAssemblyTool>()
            .AddSingleton<IMcpTool, PackageUpgradeCheckTool>()
            .AddSingleton<IMcpTool, PackageWhyTool>()
            .AddSingleton<IMcpTool, PackageContentsTool>()
            .AddSingleton<IMcpTool, PackageLicensesTool>()
            .AddSingleton<IMcpTool, NuGetConfigTool>()
            .AddSingleton<IMcpTool, DiagnosticsTool>()
            .AddSingleton<IMcpTool, AssemblyIlTool>()
            .AddSingleton<IMcpTool, SymbolIlTool>()
            .AddSingleton<IMcpTool, AssemblyAsmTool>()
            .AddSingleton<IMcpTool, SymbolAsmTool>()
            .AddSingleton<IMcpTool, TypeLayoutTool>()
            .AddSingleton<IMcpTool, DecompileTool>()
            .AddSingleton<IMcpTool, AssemblyDiffTool>()
            .AddSingleton<IMcpTool, AssemblySourcesTool>()
            .AddSingleton<IMcpTool, ResolveStackTraceTool>()
            .AddSingleton<IMcpTool, ProcessAsyncTool>()
            .AddSingleton<IMcpTool, ProcessDumpTool>()
            .AddSingleton<IMcpTool, ProcessEventsTool>()
            .AddSingleton<IMcpTool, CallPathsTool>()
            .AddSingleton<IMcpTool, ControlFlowTool>()
            .AddSingleton<IMcpTool, ThrowsTool>()
            .AddSingleton<IMcpTool, BenchmarkTool>()
            .AddSingleton<IMcpTool, EndpointsTool>()
            .AddSingleton<IMcpTool, DiRegistrationsTool>()
            .AddSingleton<IMcpTool, FindDuplicatesTool>()
            .AddSingleton<IMcpTool, VerifyPendingTool>()
            .AddSingleton<IMcpTool, RegexTestTool>()
            .AddSingleton<IMcpTool, ResourcesTool>()
            .AddSingleton<IMcpTool, ChangeContextTool>()
            .AddSingleton<IMcpTool, WorkItemsTool>()
            .AddSingleton<IMcpTool, WorkItemTool>()
            .AddSingleton<IMcpTool, PullRequestTool>()
            .AddSingleton<IMcpTool, ExplainToolTool>()
            .AddSingleton<McpServerService>()
            .BuildServiceProvider();
}
