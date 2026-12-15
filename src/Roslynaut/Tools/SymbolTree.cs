using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ModelContextProtocol;

namespace Roslynaut.Tools;

/// <summary>Navigates symbols by containment: namespace, type, member, then parameters and locals.</summary>
internal static partial class SymbolTree
{
    /// <summary>
    /// Resolves a dotted symbol path such as "Roslynaut.Tools", "WorkspaceService.GetAsync(string)" or "Program.Main.services".
    /// The first segment may name any source declaration; later segments are looked up with <see cref="GetChildrenAsync"/>.
    /// Segments match case-insensitively; a segment with a parameter or type argument list only matches that overload.
    /// A path that names nothing in source names the namespaces and types of the referenced assemblies, and their members, the same way:
    /// "System.Collections.Generic.List&lt;T&gt;.Add", "Generic.List`1" or "List&lt;&gt;.Add".
    /// </summary>
    public static async Task<IReadOnlyList<ISymbol>> ResolveAsync(Solution solution, string path, CancellationToken cancellationToken)
    {
        var segments = Split(path);
        var compilations = (await Task.WhenAll(solution.Projects.Select(project => project.GetCompilationAsync(cancellationToken)))).OfType<Compilation>().ToList();
        var own = compilations.Select(compilation => compilation.Assembly).ToHashSet<IAssemblySymbol>(ReferenceEqualityComparer.Instance);
        var name = NameOf(segments[0]);
        // The compilations' declarations, unlike SymbolFinder's index, include what source generators declare. The Program of top-level
        // statements has no declaration of its own to find.
        var symbols = compilations
            .SelectMany(compilation => compilation.GetSymbolsWithName(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase), SymbolFilter.All, cancellationToken))
            .SelectMany(symbol => OwnParts(symbol, own))
            .Concat(own.SelectMany(assembly => assembly.GlobalNamespace.GetTypeMembers(WellKnownMemberNames.TopLevelStatementsEntryPointTypeName)));
        var deepest = new List<(ISymbol Symbol, int Next)>();
        var resolved = await WalkAsync(solution, segments, symbols, deepest, cancellationToken);
        // Source first, so a path keeps naming what it named before; a referenced assembly's symbol only where the source has none.
        if (resolved.Count == 0)
            resolved = await WalkAsync(solution, segments, MetadataAssemblies(compilations, own).SelectMany(assembly => IndexOf(assembly)[name]), deepest, cancellationToken);

        resolved = [.. resolved.Distinct(SymbolEqualityComparer.Default).DistinctBy(DeclarationKey)];
        return resolved.Count > 0 ? resolved : throw new McpException(await NotFoundAsync(solution, path, segments, compilations, own, deepest, cancellationToken));
    }

    public static bool IsInSource(ISymbol symbol) => symbol.Locations.Any(location => location.IsInSource);

    /// <summary>
    /// That a tool that needs a symbol's declaration cannot take one of a referenced assembly, as a path or a position can name, with the
    /// tools that read such a symbol instead.
    /// </summary>
    public static McpException NotInSource(ISymbol symbol) => new(
        $"{symbol.ToDisplayString()} is declared in {(symbol.ContainingAssembly is { } assembly ? $"the referenced assembly {assembly.Name}" : "a referenced assembly")}, "
        + "not in the solution's source: symbol_source, decompile and symbol_il read its code.");

    /// <summary>
    /// The symbols whose declarations a scope looks into: those the path names, or for a variable its type. Throws <see cref="NotInSource"/>
    /// for a referenced assembly's, whose members the solution's analyses do not cover.
    /// </summary>
    public static async Task<List<ISymbol>> ResolveScopeAsync(Solution solution, string scope, CancellationToken cancellationToken)
    {
        List<ISymbol> roots = [.. (await ResolveAsync(solution, scope, cancellationToken)).Select(TypeOrSelf)];
        RequireSource(roots);
        return roots;
    }

    /// <summary>Throws <see cref="NotInSource"/> when none of the symbols is declared in source.</summary>
    public static void RequireSource(IReadOnlyCollection<ISymbol> symbols)
    {
        if (symbols.Count > 0 && !symbols.Any(IsInSource))
            throw NotInSource(symbols.First());
    }

    /// <summary>
    /// The symbols that the path names, from candidates for its first segment, matching each later segment among the children. Keeps in
    /// <paramref name="deepest"/> the symbols that matched the most segments, with the index of the segment their children did not match.
    /// </summary>
    private static async Task<List<ISymbol>> WalkAsync(
        Solution solution, List<string> segments, IEnumerable<ISymbol> candidates, List<(ISymbol Symbol, int Next)> deepest, CancellationToken cancellationToken)
    {
        // Each symbol with the index of the segment its children have to match. A name can span segments, as an explicit interface
        // implementation's does (System.IDisposable.Dispose).
        var pending = candidates.Where(symbol => Matches(symbol, segments[0])).Distinct(SymbolEqualityComparer.Default).Select(symbol => (Symbol: symbol, Next: 1)).ToList();
        var resolved = new List<ISymbol>();
        while (pending.Count > 0)
        {
            var next = new List<(ISymbol Symbol, int Next)>();
            foreach (var (symbol, index) in pending)
            {
                if (index == segments.Count)
                {
                    resolved.Add(symbol);
                    continue;
                }

                if (deepest.Count > 0 && index > deepest[0].Next)
                    deepest.Clear();
                if (deepest.Count == 0 || index == deepest[0].Next)
                    deepest.Add((symbol, index));

                var children = (await GetChildrenAsync(solution, symbol, cancellationToken)).ToList();
                // What the initializer of a field, property or local declares, such as a lambda's parameters, is in it too.
                if (symbol is IFieldSymbol or IPropertySymbol { IsIndexer: false } or ILocalSymbol)
                    children.AddRange(await GetDeclaredChildrenAsync(solution, symbol, cancellationToken));
                // Code names the members of an extension block by its class, as in Extensions.Shout.
                children.AddRange(children.OfType<INamedTypeSymbol>().Where(type => type.IsExtension).SelectMany(block => block.GetMembers().Where(IsDeclared)).ToList());
                // Code calls methods the compiler declares, as callees give them: the constructor of a type that declares none, a delegate's
                // Invoke, a record's Equals, ToString, == or Deconstruct.
                if (symbol is INamedTypeSymbol { InstanceConstructors: [{ IsImplicitlyDeclared: true } constructor] })
                    children.Add(constructor);
                // Only a record's and a delegate's: a class with extension blocks has the compiler's implementations of their members too, by the same names.
                if (symbol is INamedTypeSymbol named && (named.IsRecord || named.TypeKind == TypeKind.Delegate) && named.Locations.Any(location => location.IsInSource))
                    children.AddRange(named.GetMembers().Where(member => member is IMethodSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: null, MethodKind: not (MethodKind.Constructor or MethodKind.StaticConstructor) }));
                for (var end = index + 1; end <= segments.Count; end++)
                {
                    var segment = string.Join('.', segments[index..end]);
                    next.AddRange(children.Where(child => Matches(child, segment)).Select(child => (child, end)));
                }
            }

            pending = next;
        }

        return resolved;
    }

    /// <summary>
    /// That no symbol has the path, with the paths that come closest, since agents guess paths: those of the children of the symbols the
    /// path reached named like the segment that came next, and of declarations named like its last segment, or else of the referenced
    /// assemblies' namespaces and types; spelled nearly so or as part of the other name, closest first by their last segments, so a wrong
    /// container or overload or a typo takes one more call, not a search.
    /// </summary>
    private static async Task<string> NotFoundAsync(
        Solution solution, string path, List<string> segments, List<Compilation> compilations, HashSet<IAssemblySymbol> own,
        List<(ISymbol Symbol, int Next)> deepest, CancellationToken cancellationToken)
    {
        var name = NameOf(segments[^1]);
        var asked = string.Join('.', segments.Select(NameOf));
        // The children's names are those of the segment after what the path reached, which a parameter or local has, unlike the declarations.
        var candidates = new List<ISymbol>();
        foreach (var (symbol, next) in deepest)
        {
            if (NameOf(segments[next]) is { Length: > 0 } child)
                candidates.AddRange((await GetChildrenAsync(solution, symbol, cancellationToken)).Where(candidate => IsClose(candidate.Name, child)));
        }

        if (name.Length > 0)
        {
            var declared = compilations
                .SelectMany(compilation => compilation.GetSymbolsWithName(candidate => IsClose(candidate, name), SymbolFilter.All, cancellationToken))
                .SelectMany(symbol => OwnParts(symbol, own)).ToList();
            // The referenced assemblies have so many names that some contain or nearly spell almost any; so only where the source has none.
            candidates.AddRange(declared.Count > 0
                ? declared
                : MetadataAssemblies(compilations, own).SelectMany(assembly => IndexOf(assembly).Where(group => IsClose(group.Key, name)).SelectMany(group => group)));
        }

        List<string> closest = [.. candidates
            .Select(symbol => (Path: PathTo(symbol), Distance: Distance(asked, NamePath(symbol, segments.Count))))
            .OrderBy(candidate => candidate.Distance).ThenBy(candidate => candidate.Path, StringComparer.Ordinal)
            .Select(candidate => candidate.Path).Distinct().Take(5)];
        return closest is [] ? $"No symbol found for '{path}'." : $"No symbol found for '{path}'. Closest paths: {string.Join(", ", closest.Select(close => $"'{close}'"))}.";
    }

    /// <summary>The types, nested ones too, of the assemblies the projects reference, which a path names where the source has nothing.</summary>
    public static async Task<IEnumerable<INamedTypeSymbol>> ReferencedTypesAsync(Solution solution, CancellationToken cancellationToken)
    {
        var compilations = (await Task.WhenAll(solution.Projects.Select(project => project.GetCompilationAsync(cancellationToken)))).OfType<Compilation>().ToList();
        var own = compilations.Select(compilation => compilation.Assembly).ToHashSet<IAssemblySymbol>(ReferenceEqualityComparer.Instance);
        return MetadataAssemblies(compilations, own).SelectMany(assembly => IndexOf(assembly).SelectMany(group => group)).OfType<INamedTypeSymbol>()
            .DistinctBy(DeclarationKey);
    }

    /// <summary>
    /// The assemblies the projects reference, but not the projects themselves: those are declared in source, or copies of what is, as a
    /// project for another framework gives.
    /// </summary>
    private static IEnumerable<IAssemblySymbol> MetadataAssemblies(List<Compilation> compilations, HashSet<IAssemblySymbol> own)
    {
        var projects = own.Select(assembly => assembly.Identity).ToHashSet();
        return compilations.SelectMany(compilation => compilation.SourceModule.ReferencedAssemblySymbols)
            .Where(assembly => !projects.Contains(assembly.Identity)).Distinct<IAssemblySymbol>(ReferenceEqualityComparer.Instance);
    }

    /// <summary>
    /// The namespaces and types, nested ones too, of a referenced assembly by name. Its symbol outlives a snapshot, as compilations of the
    /// same references share it, so the index does too.
    /// </summary>
    private static ILookup<string, ISymbol> IndexOf(IAssemblySymbol assembly) => Indexes.GetValue(assembly, static assembly =>
    {
        var symbols = new List<ISymbol>();
        var pending = new Stack<INamespaceOrTypeSymbol>([assembly.GlobalNamespace]);
        while (pending.TryPop(out var container))
        {
            foreach (var member in container is INamespaceSymbol ns ? ns.GetMembers() : container.GetTypeMembers().Cast<INamespaceOrTypeSymbol>())
            {
                if (!member.CanBeReferencedByName)
                    continue;

                symbols.Add(member);
                pending.Push(member);
            }
        }

        return symbols.ToLookup(symbol => symbol.Name, StringComparer.OrdinalIgnoreCase);
    });

    private static readonly ConditionalWeakTable<IAssemblySymbol, ILookup<string, ISymbol>> Indexes = [];

    private static bool IsClose(string candidate, string name) =>
        candidate.Contains(name, StringComparison.OrdinalIgnoreCase)
        || candidate.Length >= 3 && name.Contains(candidate, StringComparison.OrdinalIgnoreCase)
        || Math.Abs(candidate.Length - name.Length) <= Math.Max(2, name.Length / 3) && Distance(candidate, name) <= Math.Max(2, name.Length / 3);

    /// <summary>A symbol's path, with the parameter list that picks its overload; a parameter or local by its name alone.</summary>
    private static string PathTo(ISymbol symbol)
    {
        var name = symbol is IParameterSymbol or ILocalSymbol or IRangeVariableSymbol ? symbol.Name : symbol.ToDisplayString(ShortFormat);
        return symbol.ContainingSymbol is { } container and not INamespaceSymbol { IsGlobalNamespace: true } ? $"{SymbolEntry.PathOf(container)}.{name}" : name;
    }

    /// <summary>The names of a symbol and its containers, up to count of them, as a path without parameter lists.</summary>
    private static string NamePath(ISymbol symbol, int count)
    {
        var names = new List<string>();
        for (var current = symbol; current is not (null or INamespaceSymbol { IsGlobalNamespace: true }) && names.Count < count; current = current.ContainingSymbol)
            names.Insert(0, current.Name);
        return string.Join('.', names);
    }

    /// <summary>The Levenshtein distance, ignoring case.</summary>
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1));
                diagonal = above;
            }
        }

        return row[b.Length];
    }

    /// <summary>
    /// What tells declarations apart: a file linked into several projects declares its symbols in each, as copies with the same locations,
    /// which are one declaration to whoever names it; Roslyn's references and renames take the linked copies along. Else the symbol itself.
    /// The methods the compiler declares for a record share its location, so its id tells them apart, as Equals(object) from Equals(Person).
    /// Projects that reference the same assembly can each have a symbol of it, whose symbols are one declaration by the assembly and id.
    /// </summary>
    public static object DeclarationKey(ISymbol symbol) => symbol.Locations is [{ IsInSource: true }, ..]
        ? (symbol.Kind, symbol.GetDocumentationCommentId(), string.Join('|', symbol.Locations.Select(location => $"{location.SourceTree?.FilePath}@{location.SourceSpan.Start}")))
        : symbol is not INamespaceSymbol && symbol.ContainingAssembly is { } assembly && symbol.GetDocumentationCommentId() is { } id
            ? (symbol.Kind, assembly.Identity, id)
            : symbol;

    /// <summary>
    /// For a namespace, the parts of it that the projects' own assemblies declare. A project's namespace also holds what its references declare
    /// there. For a referenced project whose references are not the project's own, such as one for another framework, those are copies of its
    /// symbols, which the path resolves to besides the originals; and copies of namespaces have whole files as locations.
    /// </summary>
    private static IEnumerable<ISymbol> OwnParts(ISymbol symbol, HashSet<IAssemblySymbol> own) =>
        symbol is INamespaceSymbol ns ? ns.ConstituentNamespaces.Where(part => own.Contains(part.ContainingAssembly)) : [symbol];

    /// <summary>The symbols declared in a symbol; for a variable, field, property or event the members of its type, but an indexer's parameters.</summary>
    public static Task<IEnumerable<ISymbol>> GetChildrenAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken) =>
        GetDeclaredChildrenAsync(solution, symbol is IPropertySymbol { IsIndexer: true } ? symbol : TypeOrSelf(symbol), cancellationToken);

    /// <summary>All symbols declared inside the roots, breadth first. Without locals, members are not looked into.</summary>
    public static async IAsyncEnumerable<ISymbol> GetDescendantsAsync(
        Solution solution, IEnumerable<ISymbol> roots, bool includeLocals, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // By declaration, so the copies of a linked file's symbols come once.
        var seen = new HashSet<object>();
        var pending = new Queue<ISymbol>(roots);
        while (pending.TryDequeue(out var symbol))
        {
            if (!includeLocals && symbol is not INamespaceOrTypeSymbol)
                continue;

            foreach (var child in await GetDeclaredChildrenAsync(solution, symbol, cancellationToken))
            {
                if (!seen.Add(DeclarationKey(child)))
                    continue;

                yield return child;
                pending.Enqueue(child);
            }
        }
    }

    /// <summary>The global namespace of every project's own assembly, to search the whole solution.</summary>
    public static async Task<IEnumerable<ISymbol>> GetRootNamespacesAsync(Solution solution, CancellationToken cancellationToken) =>
        (await Task.WhenAll(solution.Projects.Select(project => project.GetCompilationAsync(cancellationToken))))
            .Select(compilation => compilation!.Assembly.GlobalNamespace);

    /// <summary>The symbols declared inside syntax nodes: for a member its parameters and locals, for a file everything in it.</summary>
    public static async Task<IEnumerable<ISymbol>> GetDeclaredInAsync(Solution solution, IEnumerable<SyntaxNode> nodes, CancellationToken cancellationToken)
    {
        var symbols = new List<ISymbol>();
        foreach (var node in nodes)
        {
            if (solution.GetDocument(node.SyntaxTree) is not { } document)
                continue;

            var model = (await document.GetSemanticModelAsync(cancellationToken))!;
            symbols.AddRange(node.DescendantNodes().Select(child => model.GetDeclaredSymbol(child, cancellationToken)).OfType<ISymbol>().Where(IsDeclared));
        }

        return symbols;
    }

    /// <summary>
    /// A symbol, or both parts of a partial method, property or event: each part is a symbol of its own that declares only itself, and a path
    /// or a reference gives the definition part, without the code.
    /// </summary>
    public static IEnumerable<ISymbol> PartsOf(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { PartialDefinitionPart: { } definition } => [definition, symbol],
        IMethodSymbol { PartialImplementationPart: { } implementation } => [symbol, implementation],
        IPropertySymbol { PartialDefinitionPart: { } definition } => [definition, symbol],
        IPropertySymbol { PartialImplementationPart: { } implementation } => [symbol, implementation],
        IEventSymbol { PartialDefinitionPart: { } definition } => [definition, symbol],
        IEventSymbol { PartialImplementationPart: { } implementation } => [symbol, implementation],
        _ => [symbol],
    };

    /// <summary>The declarations of a symbol, with both parts of a partial member.</summary>
    public static IEnumerable<SyntaxReference> DeclarationsOf(ISymbol symbol) => PartsOf(symbol).SelectMany(part => part.DeclaringSyntaxReferences);

    public static ISymbol TypeOrSelf(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.Type,
        IParameterSymbol parameter => parameter.Type,
        IFieldSymbol field => field.Type,
        IPropertySymbol property => property.Type,
        IEventSymbol @event => @event.Type,
        _ => symbol,
    };

    private static async Task<IEnumerable<ISymbol>> GetDeclaredChildrenAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken) => symbol switch
    {
        // Namespaces in source also hold every referenced assembly's types; keep the ones from source. A referenced assembly's holds its own.
        INamespaceSymbol ns when ns.Locations.Any(location => location.IsInSource) => ns.GetMembers().Where(member => member.Locations.Any(location => location.IsInSource)),
        INamespaceSymbol ns => ns.GetMembers().Where(member => member.CanBeReferencedByName),
        // A generic type declares its type parameters, as a method does in its syntax, and an extension block its parameter; not so the
        // type of a variable, such as a Dictionary<string, int>.
        INamedTypeSymbol type when SymbolEqualityComparer.Default.Equals(type, type.OriginalDefinition) && type.Locations.Any(location => location.IsInSource) =>
            [.. type.TypeParameters, .. type.ExtensionParameter is { } parameter ? [parameter] : Array.Empty<ISymbol>(), .. type.GetMembers().Where(IsDeclared)],
        ITypeSymbol type => type.GetMembers().Where(IsDeclared),
        // The entry point of top-level statements is declared by their files, which can declare types too. Of a partial member, the
        // implementation, its last part, declares the locals; both parts declare the parameters.
        _ => await GetDeclaredInAsync(solution, (await Task.WhenAll(PartsOf(symbol).Last().DeclaringSyntaxReferences.Select(reference => reference.GetSyntaxAsync(cancellationToken))))
            .SelectMany(node => node is CompilationUnitSyntax file ? file.Members.OfType<GlobalStatementSyntax>() : (IEnumerable<SyntaxNode>)[node]), cancellationToken),
    };

    /// <summary>
    /// Excludes compiler-generated symbols, property/event accessors, and tuples: a tuple such as (p.X, p.Y) declares its type and elements,
    /// which no path reaches.
    /// </summary>
    private static bool IsDeclared(ISymbol symbol) =>
        !symbol.IsImplicitlyDeclared && symbol is not (IMethodSymbol { AssociatedSymbol: not null } or INamedTypeSymbol { IsTupleType: true } or IFieldSymbol { ContainingType.IsTupleType: true });

    /// <summary>
    /// Splits on dots outside parameter and type argument lists; a constructor's name keeps its dot, as in "Point..ctor(int)". A name may
    /// start with the @ that escapes a keyword, as signatures give it: @class is class. A metadata name's arity, as in "Dictionary`2" or a
    /// documentation ID's "Select``2", becomes the type parameter list code writes without names: Dictionary&lt;,&gt;.
    /// </summary>
    private static List<string> Split(string path)
    {
        var segments = new List<string>();
        var (depth, start) = (0, 0);
        for (var i = 0; i < path.Length; i++)
        {
            depth += path[i] switch { '(' or '<' or '[' => 1, ')' or '>' or ']' => -1, _ => 0 };
            if (path[i] == '.' && depth == 0 && i > start)
            {
                segments.Add(Segment(path[start..i]));
                start = i + 1;
            }
        }

        segments.Add(Segment(path[start..]));
        return segments;

        static string Segment(string text) => Arity().Replace(text.Trim().TrimStart('@'), match => $"<{new string(',', int.Parse(match.Groups[1].ValueSpan) - 1)}>");
    }

    [GeneratedRegex(@"`{1,2}([1-9][0-9]?)")]
    private static partial Regex Arity();

    // A compiler's name can start with '<', as <Main>$ does.
    private static string NameOf(string segment) => segment.IndexOfAny(['(', '<'], Math.Min(1, segment.Length)) is var end and >= 0 ? segment[..end].Trim() : segment.Trim();

    // Types by their names only, as code usually writes them: Classify(IShape) for Classify(Shapes.IShape).
    private static readonly SymbolDisplayFormat ShortFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    // A member's name as code declares it, without its type or parameters: operator +, implicit operator int, ~Shape, extension(string).
    private static readonly SymbolDisplayFormat NameFormat = new(miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat[] ListFormats =
    [
        SymbolDisplayFormat.CSharpErrorMessageFormat,
        SymbolDisplayFormat.CSharpErrorMessageFormat.RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier),
        ShortFormat,
        ShortFormat.RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier),
    ];

    /// <summary>
    /// Whether a symbol has a segment's name, and its parameter or type argument list if any, with types qualified fully or not at all, and
    /// with or without nullable reference annotations, as in Format(string, object) for Format(string, object?). A constructor goes by its
    /// metadata name, as results give it (.ctor), or by its type's, as code writes it; an operator or a finalizer by its metadata name
    /// (op_Addition, Finalize) or as code declares it; an explicit interface implementation by its name or by the name of what it implements.
    /// </summary>
    private static bool Matches(ISymbol symbol, string segment)
    {
        // An indexer is this[] by name, or this[string] with its parameter types.
        if (symbol is IPropertySymbol { IsIndexer: true } && segment.StartsWith("this[", StringComparison.OrdinalIgnoreCase))
            return Compact(segment).Equals("this[]", StringComparison.OrdinalIgnoreCase) || EndsWithList(symbol, Compact(segment));

        // Compact, as code can space "operator +" and "implicit operator (int, int)" either way.
        var compact = Compact(segment);
        return NamesOf(symbol).Select(Compact).Any(name => name.Length > 0 && compact.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (compact.Length == name.Length || compact[name.Length] is '(' or '<' && (EndsWithList(symbol, compact[name.Length..]) || IsConstructedWith(symbol, compact[name.Length..]))));
    }

    private static bool EndsWithList(ISymbol symbol, string list) =>
        ListFormats.Any(format => Compact(symbol.ToDisplayString(format)).EndsWith(list, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a type argument list constructs the symbol, followed by the parameter list of a generic method if any: Select&lt;,&gt;(IEnumerable&lt;TSource&gt;, Func&lt;TSource, TResult&gt;).</summary>
    private static bool IsConstructedWith(ISymbol symbol, string lists)
    {
        if (lists is not ['<', ..])
            return false;

        var depth = 0;
        for (var end = 0; end < lists.Length; end++)
        {
            depth += lists[end] switch { '<' => 1, '>' => -1, _ => 0 };
            if (depth == 0)
                return IsConstructionOf(symbol, lists[..(end + 1)]) && (end + 1 == lists.Length || symbol is IMethodSymbol && EndsWithList(symbol, lists[(end + 1)..]));
        }

        return false;
    }

    /// <summary>
    /// Whether type arguments construct a generic type or method, as results give a type that code uses, such as Box&lt;string&gt; for
    /// Box&lt;T&gt;, or as Box&lt;&gt; and Pair&lt;,&gt; name them without their type parameters.
    /// </summary>
    private static bool IsConstructionOf(ISymbol symbol, string arguments)
    {
        var arity = symbol switch { INamedTypeSymbol type => type.Arity, IMethodSymbol method => method.Arity, _ => 0 };
        if (arity == 0 || arguments is not ['<', .. var list, '>'])
            return false;

        var (depth, count) = (0, 1);
        foreach (var c in list)
        {
            depth += c switch { '(' or '<' or '[' => 1, ')' or '>' or ']' => -1, _ => 0 };
            count += c == ',' && depth == 0 ? 1 : 0;
        }

        return count == arity;
    }

    private static IEnumerable<string> NamesOf(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => [symbol.Name, symbol.ContainingType.Name],
        IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Destructor } => [symbol.Name, symbol.ToDisplayString(NameFormat)],
        INamedTypeSymbol { IsExtension: true } => ["extension"],
        IMethodSymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => [symbol.Name, implemented.Name],
        IPropertySymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => [symbol.Name, implemented.Name],
        IEventSymbol { ExplicitInterfaceImplementations: [var implemented, ..] } => [symbol.Name, implemented.Name],
        _ => [symbol.Name],
    };

    private static string Compact(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
