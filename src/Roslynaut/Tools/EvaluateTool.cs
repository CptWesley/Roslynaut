using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Roslynaut.Tools;

public sealed class EvaluateTool(WorkspaceService workspace, AssemblyLoader assemblies) : IMcpTool
{
    /// <summary>The environment variable that has to be "true" for evaluate to run code.</summary>
    public const string AllowVariable = "ROSLYNAUT_ALLOW_EVALUATE";

    private static readonly string HostPath = Path.Combine(AppContext.BaseDirectory, "Roslynaut.ScriptHost.dll");

    /// <summary>Why evaluate and benchmark are off: they run code, unless <see cref="AllowVariable"/> allows it.</summary>
    internal static string? NotAllowed =>
        string.Equals(Environment.GetEnvironmentVariable(AllowVariable), "true", StringComparison.OrdinalIgnoreCase)
            ? null
            : $"it runs code; start the server with the environment variable {AllowVariable}=true to serve it.";

    public Delegate Handler => EvaluateCodeAsync;

    public string? Unavailable => NotAllowed;

    [McpServerTool(Name = "evaluate", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Runs C# script code, such as an expression or a few statements, in a separate process that references the projects' current "
        + "code and their dependencies; returns what it wrote to the console and the value of its last expression.")]
    private async Task<Evaluation> EvaluateCodeAsync(
        [Description(ToolDefaults.ProjectPath)] string projectPath,
        [Description("C# script code. A last expression without a semicolon is the value, e.g. 'new MyApp.Parser().Parse(\"1+2\")'. "
            + "System, System.Collections.Generic, System.IO, System.Linq, System.Text and System.Threading.Tasks are imported.")] string code,
        [Description("How long it may run before it is stopped.")] int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        if (timeoutSeconds < 1)
            throw new McpException("timeoutSeconds must be at least 1.");

        var references = new List<string>();
        var projects = (await workspace.GetAsync(projectPath)).Solution.Projects.ToList();
        var names = projects.Select(project => project.AssemblyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            var compiled = await assemblies.CompileAsync(await WorkspaceService.CompilationAsBuiltAsync(project, cancellationToken));
            references.Add(compiled.Path.Value);
            // Not the projects again, which can be built for another framework there: a script takes one assembly of a name.
            references.AddRange(compiled.Dependencies.Value.Where(dependency => !names.Contains(dependency.Key)).Select(dependency => dependency.Value));
        }

        return await RunAsync(references.Distinct(StringComparer.OrdinalIgnoreCase), code, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
    }

    internal static async Task<Evaluation> RunAsync(IEnumerable<string> references, string code, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!File.Exists(HostPath))
            throw new McpException($"The script host is missing: {HostPath}");

        var input = JsonSerializer.Serialize(new { Code = code, References = references.ToArray() });
        int exitCode;
        string output;
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // Timed out here rather than in DotnetCli, whose message would be about dotnet exec rather than the code.
            stop.CancelAfter(timeout);
            try
            {
                (exitCode, output) = await DotnetCli.RunAsync(["exec", HostPath], Timeout.InfiniteTimeSpan, stop.Token, input);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new McpException($"The code did not finish within {timeout.TotalSeconds:0} seconds, so it was stopped.");
            }
        }

        // The host ends with one line of JSON; anything else is the runtime failing, or the code ending the process, which leaves nothing to say why.
        var result = output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith('{'));
        if (result is null)
        {
            throw new McpException($"The script host ended with exit code {exitCode} before it gave a result"
                + (BuildTool.Tail(output) is { Length: > 0 } tail ? $": {tail}" : ", as when the code calls Environment.Exit."));
        }

        // ponytail: a fixed cap on what the code wrote, so that a loop that writes a lot does not flood the client; page it if that is too little.
        var evaluation = JsonSerializer.Deserialize<Evaluation>(result)!;
        return evaluation with { Output = BuildLog.Truncate(evaluation.Output, MaxOutput) };
    }

    /// <summary>How much of what the code writes comes back, in characters.</summary>
    internal const int MaxOutput = 100_000;

    /// <param name="Output">What the code wrote to the console.</param>
    /// <param name="Value">The value of the last expression, formatted as the C# interactive window does.</param>
    /// <param name="Error">Compilation errors, or the exception the code threw.</param>
    public sealed record Evaluation(string Output, string? Value, string? Type, string? Error);
}
