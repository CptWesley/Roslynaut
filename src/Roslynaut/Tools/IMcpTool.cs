using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Roslynaut.Tools;

/// <summary>
/// An MCP tool discovered through DI. <see cref="Handler"/> is registered with <c>McpServerTool.Create</c>,
/// so the handler method's <c>[McpServerTool]</c> and <c>[Description]</c> attributes define the tool's name and schema.
/// </summary>
public interface IMcpTool
{
    Delegate Handler { get; }

    /// <summary>Why the tool cannot work in this server, such as a setting it needs that is missing; the server leaves it out then.</summary>
    string? Unavailable => null;
}

internal static class ToolDefaults
{
    public const string ProjectPath = "Path to a .csproj, .sln or .slnx file.";
    public const string FilePath = "Path to a C# source file in the project.";
    public const string Line = "1-based line number.";
    public const string Column = "1-based column number of the symbol.";
    // Repeated in many tools' schemas, so every word costs agents' context many times over; the server instructions say the same at length.
    public const string SymbolPath = "Symbol path: a dotted name, optionally partly qualified, e.g. 'OrderService', 'OrderService.Submit(Order)' "
        + "for one overload, 'OrderService.Submit.order' for a parameter or local, 'OrderService..ctor', 'Type.this[int]', or a referenced assembly's 'List<T>.Add'. "
        + "A result's Container + '.' + Name is a path.";
    public const string Target = "The symbol, by path; or leave this out and give filePath, line and column. " + SymbolPath;
    public const string TargetFilePath = "With line and column, instead of a symbol path: the C# file that contains the symbol.";
    public const string Page ="0-based page number; hasMore in the result tells whether a next page exists.";
    public const string PageSize = "Number of results per page.";
    public const int DefaultPageSize = 100;
}

public sealed record SourceLocation(string FilePath, int Line, int Column, string Text)
{
    public static SourceLocation From(Location location)
    {
        var start = location.GetLineSpan().StartLinePosition;
        var text = location.SourceTree!.GetText().Lines[start.Line].ToString().Trim();
        return new(location.SourceTree.FilePath, start.Line + 1, start.Character + 1, text);
    }

    /// <summary>
    /// A location in a file that is not C# code, as analyzers report diagnostics in additional files, global configs and project files; with
    /// the line of the file's text, if that is at hand.
    /// </summary>
    public static SourceLocation From(FileLinePositionSpan span, SourceText? text)
    {
        var start = span.StartLinePosition;
        var line = text is not null && start.Line < text.Lines.Count ? text.Lines[start.Line].ToString().Trim() : "";
        return new(span.Path, start.Line + 1, start.Character + 1, line);
    }
}

public sealed record SymbolEntry(string Name, string Kind, string Signature, string? Container, SourceLocation? Location)
{
    // The default format omits the type of locals.
    internal static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.CSharpErrorMessageFormat.AddLocalOptions(SymbolDisplayLocalOptions.IncludeType);

    public static SymbolEntry From(ISymbol symbol, Location? location = null) => new(
        // An extension block has no name; a path names it as its container does, extension(string).
        symbol is INamedTypeSymbol { IsExtension: true, ContainingType: { } type } ? symbol.ToDisplayString()[(type.ToDisplayString().Length + 1)..] : symbol.Name,
        KindOf(symbol),
        symbol.ToDisplayString(Format),
        symbol.ContainingSymbol is { } container and not INamespaceSymbol { IsGlobalNamespace: true } ? PathOf(container) : null,
        (location ?? symbol.Locations.FirstOrDefault(l => l.IsInSource)) is { } source ? SourceLocation.From(source) : null);

    /// <summary>
    /// A container as a symbol path names it, so that the path plus a name is one: a lambda by the member it is in, a local function within
    /// its member, and top-level statements as Program.&lt;Main&gt;$.
    /// </summary>
    public static string PathOf(ISymbol container) => container switch
    {
        IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } lambda => PathOf(lambda.ContainingSymbol),
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } function => $"{PathOf(function.ContainingSymbol)}.{function.ToDisplayString()}",
        IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName } main => $"{main.ContainingType.ToDisplayString()}.{main.Name}",
        _ => container.ToDisplayString(),
    };

    public static string KindOf(ISymbol symbol) => symbol is INamedTypeSymbol type ? type.TypeKind.ToString() : symbol.Kind.ToString();
}
