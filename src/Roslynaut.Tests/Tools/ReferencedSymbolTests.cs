using Microsoft.CodeAnalysis;
using ModelContextProtocol;
using Roslynaut.Tools;

namespace Roslynaut.Tests.Tools;

/// <summary>
/// The tools that need a symbol's declaration refuse a referenced assembly's, as a path or a position can name, saying where it is declared
/// and which tools read its code, rather than failing on the missing declaration or finding nothing.
/// </summary>
public class ReferencedSymbolTests
{
    private static readonly Solution Solution = TestSolution.Create("namespace App { class Widget { public int Speed; public void Spin() { System.Math.Max(1, 2); } } }");

    private const string Refusal = "System.Math.Max(int, int) is declared in the referenced assembly System.Private.CoreLib, not in the solution's source: "
        + "symbol_source, decompile and symbol_il read its code.";

    private static async Task<IReadOnlyList<ISymbol>> MaxAsync() => await SymbolTree.ResolveAsync(Solution, "System.Math.Max(int, int)", CancellationToken.None);

    private static IEnumerable<TestCaseData> Tools()
    {
        yield return new TestCaseData(new Func<Task>(async () => await SymbolEdits.EditAsync(Solution, await MaxAsync(), SymbolEdits.Placement.Replace, "", null, null, CancellationToken.None)))
            .SetName("ReplaceSymbolBody_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await SymbolEdits.EditAsync(Solution, await MaxAsync(), SymbolEdits.Placement.After, "", null, null, CancellationToken.None)))
            .SetName("InsertAfterSymbol_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await SymbolEdits.SafeDeleteAsync(Solution, await MaxAsync(), CancellationToken.None)))
            .SetName("SafeDelete_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await RenameSymbolTool.RenameAsync(Solution, await MaxAsync(), "Most", false, CancellationToken.None)))
            .SetName("Rename_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await DialogRefactorings.ChangeSignatureAsync(Solution, (await MaxAsync())[0], [], CancellationToken.None)))
            .SetName("ChangeSignature_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await CalleesTool.FindAsync(Solution, await MaxAsync(), CancellationToken.None)))
            .SetName("Callees_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await ControlFlowTool.AnalyzeAsync(Solution, (await MaxAsync())[0], null, CancellationToken.None)))
            .SetName("ControlFlow_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () => await CodeScope.ResolveAsync(Solution, "System.Math.Max(int, int)", CancellationToken.None)))
            .SetName("SearchScope_RefusesAReferencedSymbol");
        yield return new TestCaseData(new Func<Task>(async () =>
            {
                using var assemblies = new AssemblyLoader();
                await SymbolAsmTool.DisassembleAsync(Solution, assemblies, "System.Math.Max(int, int)", [], null, CancellationToken.None);
            }))
            .SetName("SymbolAsm_RefusesAReferencedSymbol");
    }

    [TestCaseSource(nameof(Tools))]
    public async Task Refuses(Func<Task> call) => await call.Should().ThrowAsync<McpException>().WithMessage(Refusal);

    [Test]
    public async Task ExtractInterface_AndMoveToNamespace_RefuseAReferencedType()
    {
        var math = (INamedTypeSymbol)(await SymbolTree.ResolveAsync(Solution, "System.Math", CancellationToken.None)).Single();

        await FluentActions.Awaiting(() => DialogRefactorings.ExtractInterfaceAsync(Solution, math, null, null, false, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("System.Math is declared in the referenced assembly System.Private.CoreLib, *");
        await FluentActions.Awaiting(() => DialogRefactorings.MoveToNamespaceAsync(Solution, math, "Other", CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("System.Math is declared in the referenced assembly System.Private.CoreLib, *");
    }

    // A scope of a variable stands for its type, whose members, of a referenced assembly's type, the solution need not use or have code of.
    [Test]
    public async Task UnusedSymbols_AndCodeMetrics_RefuseAScopeOfAReferencedType()
    {
        await FluentActions.Awaiting(() => UnusedSymbolsTool.FindAsync(Solution, "Widget.Speed", includePublic: true, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("int is declared in the referenced assembly System.Private.CoreLib, *");
        await FluentActions.Awaiting(() => CodeMetricsTool.MeasureAsync(Solution, "System.Math", MetricsLevel.Members, false, CancellationToken.None))
            .Should().ThrowAsync<McpException>().WithMessage("System.Math is declared in the referenced assembly System.Private.CoreLib, *");
    }
}
