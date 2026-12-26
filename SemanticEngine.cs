using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CodeQuery;

internal sealed class SemanticEngine
{
    private static readonly SymbolDisplayFormat Minimal = SymbolDisplayFormat.MinimallyQualifiedFormat;

    private readonly Solution _solution;
    private readonly List<Compilation> _compilations;
    private readonly string _root;

    public List<string> Warnings { get; } = new();

    private SemanticEngine(Solution solution, List<Compilation> compilations, string root)
    {
        _solution = solution;
        _compilations = compilations;
        _root = root;
    }

    public static async Task<SemanticEngine> LoadAsync(string target)
    {
        if (!MSBuildLocator.IsRegistered)
            MSBuildLocator.RegisterDefaults();

        var workspace = MSBuildWorkspace.Create();
        var failures = new List<string>();
        using var failedReg = workspace.RegisterWorkspaceFailedHandler(
            e =>
            {
                if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                    failures.Add(e.Diagnostic.Message);
            },
            null);

        Solution solution;
        string root;
        if (Directory.Exists(target))
        {
            root = target;
            var sln = Directory.EnumerateFiles(target, "*.slnx")
                .Concat(Directory.EnumerateFiles(target, "*.sln"))
                .FirstOrDefault();
            if (sln is not null)
            {
                solution = await workspace.OpenSolutionAsync(sln, (IProgress<ProjectLoadProgress>?)null, CancellationToken.None);
            }
            else
            {
                var projs = FindCsprojs(target);
                if (projs.Count == 0)
                    throw new InvalidOperationException($"no .slnx/.sln/.csproj found under {target}");
                foreach (var p in projs)
                    await workspace.OpenProjectAsync(p, (IProgress<ProjectLoadProgress>?)null, CancellationToken.None);
                solution = workspace.CurrentSolution;
            }
        }
        else if (target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            root = Path.GetDirectoryName(Path.GetFullPath(target))!;
            var proj = await workspace.OpenProjectAsync(target, (IProgress<ProjectLoadProgress>?)null, CancellationToken.None);
            solution = proj.Solution;
        }
        else
        {
            root = Path.GetDirectoryName(Path.GetFullPath(target))!;
            solution = await workspace.OpenSolutionAsync(target, (IProgress<ProjectLoadProgress>?)null, CancellationToken.None);
        }

        var csProjects = new List<Project>();
        foreach (var p in solution.Projects)
        {
            if (p.Language == LanguageNames.CSharp)
                csProjects.Add(p);
        }

        var compilationTasks = new Task<Compilation?>[csProjects.Count];
        for (var i = 0; i < csProjects.Count; i++)
            compilationTasks[i] = csProjects[i].GetCompilationAsync();

        var allCompilations = await Task.WhenAll(compilationTasks);

        var compilations = new List<Compilation>(allCompilations.Length);
        foreach (var c in allCompilations)
        {
            if (c is not null)
                compilations.Add(c);
        }

        if (compilations.Count == 0)
        {
            throw new InvalidOperationException(failures.Count > 0
                ? "no C# compilations loaded: " + failures[0]
                : "no C# compilations loaded");
        }

        return new SemanticEngine(solution, compilations, root);
    }

    public async Task<List<QueryResult>> ExecuteAsync(string command, string query)
    {
        var names = Names(query);
        if (names.Count > 1 && command is not ("symbols" or "outline"))
        {
            Warnings.Add($"'{command}' accepts a single query; use the first name only");
            names = names[..1];
        }

        var results = new List<QueryResult>();
        foreach (var name in names)
            results.AddRange(await ExecuteSingleAsync(command, name));
        return results;
    }

    internal static List<string> Names(string query) =>
        query.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0)
            .ToList();

    private async Task<List<QueryResult>> ExecuteSingleAsync(string command, string query) => command switch
    {
        "symbols" => FindSymbols(query),
        "callers" => await ReferencesAsync(command, query, excludeDeclarations: true),
        "refs" => await ReferencesAsync(command, query, excludeDeclarations: false),
        "implementors" => FindImplementors(query),
        "inheritors" => FindInheritors(query),
        "outline" => Outline(query),
        "body" => Body(query),
        _ => throw new ArgumentException($"unknown command: {command}"),
    };

    // ---- symbol resolution -------------------------------------------------

    private List<ISymbol> Resolve(string query)
    {
        query = query.Trim();
        if (query.EndsWith("()", StringComparison.Ordinal))
            query = query[..^2];

        var parts = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new ArgumentException("empty query");

        string simple = parts[^1];
        var candidates = new List<ISymbol>();
        foreach (var c in _compilations)
            candidates.AddRange(c.GetSymbolsWithName(simple, SymbolFilter.Type | SymbolFilter.Member));

        List<ISymbol> matched;
        if (parts.Length == 1)
        {
            matched = candidates;
        }
        else
        {
            matched = candidates
                .Where(s =>
                {
                    var full = FullName(s);
                    return full == query || full.EndsWith("." + query, StringComparison.Ordinal);
                })
                .ToList();
            if (matched.Count == 0)
            {
                Console.Error.WriteLine($"warning: '{query}' matched no full symbol name; falling back to simple-name '{simple}' matches");
                matched = candidates;
            }
        }

        return matched
            .GroupBy(s => FullName(s) + "|" + (s.Locations.FirstOrDefault()?.SourceTree?.FilePath ?? ""))
            .Select(g => g.First())
            .ToList();
    }

    private static string FullName(ISymbol s)
    {
        var parts = new List<string>();
        for (ISymbol? cur = s;
             cur is not null && cur.Kind is not (SymbolKind.NetModule or SymbolKind.Assembly or SymbolKind.ErrorType);
             cur = cur.ContainingSymbol)
        {
            var name = cur.Name;
            int tick = name.IndexOf('`');
            parts.Add(tick >= 0 ? name[..tick] : name);
        }
        parts.Reverse();
        return string.Join('.', parts);
    }

    // ---- commands ----------------------------------------------------------

    private List<QueryResult> FindSymbols(string query)
    {
        var results = new List<QueryResult>();
        foreach (var sym in Resolve(query))
        {
            foreach (var loc in sym.Locations.Where(l => l.IsInSource))
            {
                var span = loc.GetLineSpan();
                results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(sym), LineText(loc)));
            }
        }
        results = Dedup(results);
        if (results.Count == 0)
            WarnNoMatch(query, "symbols");
        return results;
    }

    private void WarnNoMatch(string query, string command)
    {
        var suggestions = SuggestNames(query).ToList();
        Warnings.Add(suggestions.Count > 0
            ? $"no {command} results for '{query}'; did you mean: {string.Join(", ", suggestions)}?"
            : $"no {command} results for '{query}'");
    }

    private IEnumerable<string> SuggestNames(string query)
    {
        var last = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(query);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in AllTypes())
        {
            candidates.Add(type.Name);
            foreach (var m in type.GetMembers())
            {
                if (m.IsImplicitlyDeclared || m.Name.StartsWith("get_", StringComparison.Ordinal) ||
                    m.Name.StartsWith("set_", StringComparison.Ordinal) ||
                    m.Name.StartsWith("__", StringComparison.Ordinal))
                    continue;
                if (m.Locations.Any(l => l.IsInSource))
                    candidates.Add(m.Name);
            }
        }

        return candidates
            .Where(c => !string.Equals(c, last, StringComparison.OrdinalIgnoreCase))
            .Select(c => (Name: c, Score: Similarity(last, c)))
            .Where(t => t.Score > 0)
            .OrderByDescending(t => t.Score)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Take(3)
            .Select(t => t.Name);
    }

    // Prefix > substring > edit-distance <=2 (fat-finger) > camel-humps;
    // mirrors the fuzzy ranking an IDE uses (Roslyn's own PatternMatcher is
    // internal in 5.12, hence this local version).
    private static int Similarity(string query, string candidate)
    {
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 100 - Math.Min(candidate.Length, 99);
        if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 60 - Math.Min(candidate.Length, 59);
        int dist = Levenshtein(query, candidate);
        if (dist is > 0 and <= 2)
            return 50 - dist * 5 - Math.Min(candidate.Length - query.Length, 19);
        if (CamelHumpsMatch(query, candidate))
            return 30 - Math.Min(candidate.Length, 29);
        return 0;
    }

    private static int Levenshtein(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2)
            return 3;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static bool CamelHumpsMatch(string query, string candidate)
    {
        // each query char matches candidate chars in order; a char that does not
        // continue the previous match contiguously must land on a word start
        // (uppercase hump, digit, or after '_'/'.'), as in IDE fuzzy matching
        int ci = 0;
        int prevEnd = -1;
        for (int qi = 0; qi < query.Length; qi++)
        {
            char qc = char.ToLowerInvariant(query[qi]);
            while (ci < candidate.Length)
            {
                bool contiguous = ci == prevEnd;
                bool wordStart = ci == 0 || char.IsUpper(candidate[ci]) || char.IsDigit(candidate[ci]) ||
                                 candidate[ci - 1] == '_' || candidate[ci - 1] == '.';
                if (char.ToLowerInvariant(candidate[ci]) == qc && (contiguous || wordStart))
                    break;
                ci++;
            }
            if (ci >= candidate.Length)
                return false;
            prevEnd = ci + 1;
            ci++;
        }
        return true;
    }


    private async Task<List<QueryResult>> ReferencesAsync(string command, string query, bool excludeDeclarations)
    {
        var results = new List<QueryResult>();
        foreach (var sym in Resolve(query))
        {
            if (!excludeDeclarations)
            {
                // FindReferencesAsync groups carry reference sites only; declaration
                // locations must be added explicitly to honor the refs contract
                foreach (var dr in sym.DeclaringSyntaxReferences)
                {
                    var decl = dr.GetSyntax().GetLocation();
                    var declSpan = decl.GetLineSpan();
                    results.Add(new QueryResult(Rel(declSpan.Path), declSpan.StartLinePosition.Line + 1, KindOf(sym), LineText(decl)));
                }
            }

            var refs = await SymbolFinder.FindReferencesAsync(sym, _solution);
            foreach (var r in refs)
            {
                foreach (var loc in r.Locations)
                {
                    if (!loc.Location.IsInSource)
                        continue;
                    if (excludeDeclarations && IsDeclaration(loc.Location, sym))
                        continue;
                    var span = loc.Location.GetLineSpan();
                    results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(sym), LineText(loc.Location)));
                }
            }
        }

        if (results.Count == 0)
            WarnNoMatch(query, command);
        return Dedup(results);
    }

    private List<QueryResult> FindImplementors(string query)
    {
        var targets = Resolve(query).OfType<INamedTypeSymbol>().Select(FullName).ToHashSet();
        if (targets.Count == 0)
            throw new InvalidOperationException($"no type named '{query}'");

        var results = new List<QueryResult>();
        foreach (var type in AllTypes())
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface))
                continue;
            if (type.AllInterfaces.Any(i => targets.Contains(FullName(i))))
                results.Add(TypeResult(type));
        }
        return Dedup(results);
    }

    private List<QueryResult> FindInheritors(string query)
    {
        var targets = Resolve(query).OfType<INamedTypeSymbol>().Select(FullName).ToHashSet();
        if (targets.Count == 0 && ResolveExternalType(query) is { } external)
            targets.Add(FullName(external));
        if (targets.Count == 0)
            throw new InvalidOperationException($"no type named '{query}'");

        var results = new List<QueryResult>();
        foreach (var type in AllTypes())
        {
            bool derived = false;
            for (var b = type.BaseType; b is not null; b = b.BaseType)
            {
                if (targets.Contains(FullName(b)))
                {
                    derived = true;
                    break;
                }
            }
            if (!derived && type.TypeKind == TypeKind.Interface && type.AllInterfaces.Any(i => targets.Contains(FullName(i))))
                derived = true;
            if (derived)
                results.Add(TypeResult(type));
        }
        return Dedup(results);
    }

    // Resolve() only searches source-declared symbols, so BCL base types like
    // System.Exception are invisible to inheritors without this fallback
    private INamedTypeSymbol? ResolveExternalType(string query)
    {
        if (query.IndexOf('.') >= 0)
        {
            foreach (var c in _compilations)
            {
                if (c.GetTypeByMetadataName(query) is { } qualified)
                    return qualified;
            }
            return null;
        }

        // the simple name lives in some referenced assembly's global namespace
        foreach (var c in _compilations)
        {
            if (FindTypeIn(c.Assembly.GlobalNamespace, query) is { } found)
                return found;
            foreach (var r in c.References)
            {
                if (c.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol asm &&
                    FindTypeIn(asm.GlobalNamespace, query) is { } external)
                    return external;
            }
        }
        return null;
    }

    private static INamedTypeSymbol? FindTypeIn(INamespaceSymbol ns, string name)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
            {
                if (FindTypeIn(child, name) is { } found)
                    return found;
            }
            else if (member is INamedTypeSymbol type && type.Name == name)
            {
                return type;
            }
        }
        return null;
    }

    private IEnumerable<INamedTypeSymbol> AllTypes()
    {
        foreach (var c in _compilations)
        {
            foreach (var type in VisitTypes(c.Assembly.GlobalNamespace))
                yield return type;
        }
    }

    private static IEnumerable<INamedTypeSymbol> VisitTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            switch (member)
            {
                case INamespaceSymbol ns:
                    foreach (var t in VisitTypes(ns))
                        yield return t;
                    break;
                case INamedTypeSymbol type:
                    yield return type;
                    foreach (var nested in VisitTypes(type))
                        yield return nested;
                    break;
            }
        }
    }

    private QueryResult TypeResult(INamedTypeSymbol type)
    {
        var loc = type.Locations.First(l => l.IsInSource);
        var span = loc.GetLineSpan();
        return new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(type), HeaderLine(type));
    }

    private List<QueryResult> Outline(string query)
    {
        var results = new List<QueryResult>();
        var type = Resolve(query).OfType<INamedTypeSymbol>().FirstOrDefault();
        if (type is null)
        {
            WarnNoMatch(query, "outline");
            return results;
        }

        var headerLoc = type.Locations.FirstOrDefault(l => l.IsInSource);
        if (headerLoc is not null)
        {
            var span = headerLoc.GetLineSpan();
            results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, "type", HeaderLine(type)));
        }
        AddMembers(type, results, 0);
        return Dedup(results);
    }

    private void AddMembers(INamedTypeSymbol type, List<QueryResult> results, int depth)
    {
        const string indent = "  ";
        foreach (var m in type.GetMembers())
        {
            if (m.IsImplicitlyDeclared)
                continue;

            var loc = m.Locations.FirstOrDefault(l => l.IsInSource);
            if (loc is null)
                continue;
            var span = loc.GetLineSpan();

            if (m is INamedTypeSymbol nested)
            {
                results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(nested), indent + HeaderLine(nested)));
                if (depth < 1)
                    AddMembers(nested, results, depth + 1);
                continue;
            }

            results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(m), indent + MemberLine(m)));
        }
    }

    private List<QueryResult> Body(string query)
    {
        var results = new List<QueryResult>();
        foreach (var sym in Resolve(query))
        {
            foreach (var dr in sym.DeclaringSyntaxReferences)
            {
                var node = dr.GetSyntax();
                // a bare variable declarator shows only the field name; the enclosing
                // declaration carries the type and modifiers
                if (node is VariableDeclaratorSyntax && node.Parent?.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax)
                    node = node.Parent.Parent;
                var span = node.GetLocation().GetLineSpan();
                results.Add(new QueryResult(Rel(span.Path), span.StartLinePosition.Line + 1, KindOf(sym), node.ToString()));
            }
        }
        return Dedup(results);
    }

    // ---- helpers -----------------------------------------------------------

    private string HeaderLine(INamedTypeSymbol t)
    {
        string kind = t.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => t.IsRecord ? "record struct" : "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => t.IsRecord ? "record" : "class",
        };

        var name = t.ToDisplayString(new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters));

        var bases = new List<string>();
        if (t.TypeKind == TypeKind.Enum)
        {
            // enums have System.Enum as a base — show only a non-default underlying type
            if (t.EnumUnderlyingType is { SpecialType: not SpecialType.System_Int32 } underlying)
                bases.Add(underlying.ToDisplayString(Minimal));
        }
        else
        {
            if (t.BaseType is { SpecialType: not SpecialType.System_Object } b)
                bases.Add(b.ToDisplayString(Minimal));
            bases.AddRange(t.Interfaces.Select(i => i.ToDisplayString(Minimal)));
        }

        var declMods = (t.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as BaseTypeDeclarationSyntax)?
            .Modifiers
            .Where(x => !IsAccessibilityKeyword(x))
            .Select(x => x.Text)
            .ToList();
        var mods = declMods is { Count: > 0 } ? string.Join(' ', declMods) + " " : "";

        return bases.Count > 0
            ? $"{mods}{kind} {name} : {string.Join(", ", bases)}"
            : $"{mods}{kind} {name}";
    }

    private static string MemberLine(ISymbol m)
    {
        string acc = m.DeclaredAccessibility switch
        {
            Accessibility.Public => "public ",
            Accessibility.Private => "private ",
            Accessibility.Protected => "protected ",
            Accessibility.Internal => "internal ",
            Accessibility.ProtectedOrInternal => "protected internal ",
            Accessibility.ProtectedAndInternal => "private protected ",
            _ => "",
        };

        string mods = "";
        var syntax = m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if (syntax is VariableDeclaratorSyntax vd)
            syntax = vd.Parent?.Parent; // declarator → variable declaration → field declaration (holds the modifiers)
        var modifierTokens = syntax switch
        {
            MethodDeclarationSyntax md => md.Modifiers,
            PropertyDeclarationSyntax pd => pd.Modifiers,
            FieldDeclarationSyntax fd => fd.Modifiers,
            ConstructorDeclarationSyntax cd => cd.Modifiers,
            EventDeclarationSyntax ed => ed.Modifiers,
            EventFieldDeclarationSyntax efd => efd.Modifiers,
            _ => default,
        };
        // accessibility is already covered by `acc`; keep only behavioural modifiers
        var behavioural = modifierTokens
            .Where(t => !IsAccessibilityKeyword(t))
            .Select(t => t.Text)
            .ToList();
        if (behavioural.Count > 0)
            mods = string.Join(' ', behavioural) + " ";

        return acc + mods + m.ToDisplayString(Minimal);
    }

    private static bool IsAccessibilityKeyword(SyntaxToken t) =>
        t.IsKind(SyntaxKind.PublicKeyword) || t.IsKind(SyntaxKind.PrivateKeyword) ||
        t.IsKind(SyntaxKind.InternalKeyword) || t.IsKind(SyntaxKind.ProtectedKeyword);

    private bool IsDeclaration(Location loc, ISymbol sym)
    {
        foreach (var dr in sym.DeclaringSyntaxReferences)
        {
            if (dr.SyntaxTree.FilePath == loc.SourceTree?.FilePath && dr.Span.Contains(loc.SourceSpan))
                return true;
        }
        return false;
    }

    private string Rel(string path)
    {
        var rel = Path.GetRelativePath(_root, path);
        return rel.StartsWith("..", StringComparison.Ordinal) ? path : rel;
    }

    private static bool IsUserCode(string path)
    {
        var p = path.Replace('\\', '/');
        return !p.Contains("/obj/", StringComparison.Ordinal) &&
               !p.Contains("/bin/", StringComparison.Ordinal) &&
               !p.StartsWith("obj/", StringComparison.Ordinal) &&
               !p.StartsWith("bin/", StringComparison.Ordinal);
    }

    private static string LineText(Location loc)
    {
        var tree = loc.SourceTree;
        if (tree is null)
            return "";
        int idx = loc.GetLineSpan().StartLinePosition.Line;
        var lines = tree.GetText().Lines;
        if (idx < 0 || idx >= lines.Count)
            return "";
        var text = lines[idx].ToString().Trim();
        return text;
    }

    private static string KindOf(ISymbol s) => s switch
    {
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Class => t.IsRecord ? "record" : "class",
            TypeKind.Interface => "interface",
            TypeKind.Struct => t.IsRecord ? "record struct" : "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "type",
        },
        IMethodSymbol m => m.MethodKind switch
        {
            MethodKind.Constructor => "ctor",
            MethodKind.Destructor => "dtor",
            MethodKind.StaticConstructor => "ctor",
            _ => "method",
        },
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamespaceSymbol => "namespace",
        _ => s.Kind.ToString().ToLowerInvariant(),
    };

    private static List<QueryResult> Dedup(List<QueryResult> results)
    {
        var seen = new HashSet<(string, int, string)>();
        var unique = new List<QueryResult>(results.Count);
        foreach (var r in results)
        {
            if (IsUserCode(r.File) && seen.Add((r.File, r.Line, r.Text)))
                unique.Add(r);
        }
        return unique;
    }

    private static List<string> FindCsprojs(string dir)
    {
        var projs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] subdirs;
            string[] files;
            try
            {
                subdirs = Directory.GetDirectories(d);
                files = Directory.GetFiles(d, "*.csproj");
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var s in subdirs)
            {
                if (!s.EndsWith($"{Path.DirectorySeparatorChar}bin", StringComparison.Ordinal) &&
                    !s.EndsWith($"{Path.DirectorySeparatorChar}obj", StringComparison.Ordinal))
                    stack.Push(s);
            }
            projs.AddRange(files);
        }
        projs.Sort(StringComparer.Ordinal);
        return projs;
    }
}
