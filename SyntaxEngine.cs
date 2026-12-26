using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeQuery;

internal static class SyntaxEngine
{
    private static readonly string[] ExcludedSegments =
        ["/bin/", "/obj/", "/.git/", "/node_modules/"];

    public static List<QueryResult> Execute(string target, string command, string query)
    {
        string root = Directory.Exists(target)
            ? Path.GetFullPath(target)
            : Path.GetDirectoryName(Path.GetFullPath(target))!;

        query = query.Trim();
        if (query.Length == 0)
            throw new ArgumentException("empty query");

        var names = SemanticEngine.Names(query);
        if (names.Count > 1 && command is not ("symbols" or "outline"))
        {
            Console.Error.WriteLine($"warning: '{command}' accepts a single query; use the first name only");
            names = names[..1];
        }

        // resolve the trailing dot segment once per name, not per parsed file
        var simples = new string[names.Count];
        for (int i = 0; i < names.Count; i++)
            simples[i] = names[i].Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];

        // stream one file at a time so only a single parse tree is alive at once
        var results = new List<QueryResult>();
        if (names.Count == 0)
            return results;
        // names of every declaration seen while scanning, used only to suggest
        // alternatives when a symbols query matches nothing
        HashSet<string>? seenNames = command == "symbols" ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var f in EnumerateCs(root))
        {
            SyntaxTree tree;
            try
            {
                tree = CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            switch (command)
            {
                case "symbols":
                    foreach (var simple in simples)
                        ScanSymbols(results, root, f, tree, simple, seenNames);
                    break;
                case "callers":
                    foreach (var simple in simples)
                        ScanReferences(results, root, f, tree, simple, invocationOnly: true);
                    break;
                case "refs":
                    foreach (var simple in simples)
                        ScanReferences(results, root, f, tree, simple, invocationOnly: false);
                    break;
                case "implementors" or "inheritors":
                    foreach (var simple in simples)
                        ScanDerived(results, root, f, tree, simple);
                    break;
                case "outline":
                    foreach (var simple in simples)
                        ScanOutline(results, root, f, tree, simple);
                    break;
                case "body":
                    foreach (var simple in simples)
                        ScanBody(results, root, f, tree, simple);
                    break;
                default:
                    throw new ArgumentException($"unknown command: {command}");
            }
        }
        if (results.Count == 0)
            WarnNoResults(query, seenNames);
        return Dedup(results);
    }

    private static void WarnNoResults(string query, HashSet<string>? seenNames)
    {
        var message = $"no results for '{query}'";
        if (seenNames is { Count: > 0 })
        {
            var suggestions = new List<string>();
            foreach (var n in seenNames)
            {
                if (n.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    query.Contains(n, StringComparison.OrdinalIgnoreCase))
                    suggestions.Add(n);
            }
            suggestions.Sort(StringComparer.Ordinal);
            if (suggestions.Count > 0)
                message += $"; did you mean: {string.Join(", ", suggestions.Take(5))}?";
        }
        Console.Error.WriteLine($"warning: {message}");
    }

    // ---- per-file scans (single DescendantNodes pass each) -----------------

    private static void ScanSymbols(List<QueryResult> results, string root, string path, SyntaxTree tree, string simple, HashSet<string>? seenNames)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax t when t.Identifier.ValueText == simple:
                    results.Add(At(root, path, t, KindOf(t), HeaderOf(t)));
                    break;
                case BaseTypeDeclarationSyntax t:
                    seenNames?.Add(t.Identifier.ValueText);
                    break;
                case DelegateDeclarationSyntax d when d.Identifier.ValueText == simple:
                    results.Add(At(root, path, d, "delegate", HeaderOf(d)));
                    break;
                case DelegateDeclarationSyntax d:
                    seenNames?.Add(d.Identifier.ValueText);
                    break;
                case MethodDeclarationSyntax m when m.Identifier.ValueText == simple:
                    results.Add(At(root, path, m, "method", SignatureOf(m)));
                    break;
                case MethodDeclarationSyntax m:
                    seenNames?.Add(m.Identifier.ValueText);
                    break;
                case ConstructorDeclarationSyntax c when c.Identifier.ValueText == simple:
                    results.Add(At(root, path, c, "ctor", SignatureOf(c)));
                    break;
                case PropertyDeclarationSyntax p when p.Identifier.ValueText == simple:
                    results.Add(At(root, path, p, "property", SignatureOf(p)));
                    break;
                case PropertyDeclarationSyntax p:
                    seenNames?.Add(p.Identifier.ValueText);
                    break;
                case EventDeclarationSyntax e when e.Identifier.ValueText == simple:
                    results.Add(At(root, path, e, "event", SignatureOf(e)));
                    break;
                case EventDeclarationSyntax e:
                    seenNames?.Add(e.Identifier.ValueText);
                    break;
                case FieldDeclarationSyntax f:
                    AddFieldVars(results, root, path, f, f.Declaration, "field", SignatureOf(f), simple);
                    if (seenNames is not null)
                        foreach (var v in f.Declaration.Variables)
                            seenNames.Add(v.Identifier.ValueText);
                    break;
                case EventFieldDeclarationSyntax ef:
                    AddFieldVars(results, root, path, ef, ef.Declaration, "event", SignatureOf(ef), simple);
                    if (seenNames is not null)
                        foreach (var v in ef.Declaration.Variables)
                            seenNames.Add(v.Identifier.ValueText);
                    break;
            }
        }
    }

    private static void ScanReferences(List<QueryResult> results, string root, string path, SyntaxTree tree, string simple, bool invocationOnly)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is IdentifierNameSyntax id)
            {
                if (id.Identifier.ValueText != simple)
                    continue;
                if (invocationOnly && !IsInvocationSite(id))
                    continue;
                results.Add(At(root, path, id, "ref", LineText(node)));
                continue;
            }

            if (invocationOnly)
                continue;

            // declaration sites so `refs` mirrors semantic output
            if (IsDeclarationNode(node) && DeclName(node) == simple)
            {
                results.Add(At(root, path, node, "decl", SignatureOf(node)));
                continue;
            }
            switch (node)
            {
                case FieldDeclarationSyntax f:
                    AddFieldVars(results, root, path, f, f.Declaration, "decl", SignatureOf(f), simple);
                    break;
                case EventFieldDeclarationSyntax ef:
                    AddFieldVars(results, root, path, ef, ef.Declaration, "decl", SignatureOf(ef), simple);
                    break;
            }
        }
    }

    private static void ScanDerived(List<QueryResult> results, string root, string path, SyntaxTree tree, string simple)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is not TypeDeclarationSyntax decl || decl.BaseList is null)
                continue;
            foreach (var bt in decl.BaseList.Types)
            {
                if (BaseName(bt) == simple)
                {
                    results.Add(At(root, path, decl, KindOf(decl), HeaderOf(decl)));
                    break;
                }
            }
        }
    }

    private static void ScanOutline(List<QueryResult> results, string root, string path, SyntaxTree tree, string simple)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case TypeDeclarationSyntax t when t.Identifier.ValueText == simple:
                    results.Add(At(root, path, t, KindOf(t), HeaderOf(t)));
                    foreach (var member in t.Members)
                        results.Add(At(root, path, member, KindOf(member), "  " + SignatureOf(member)));
                    break;
                case EnumDeclarationSyntax e when e.Identifier.ValueText == simple:
                    results.Add(At(root, path, e, "enum", HeaderOf(e)));
                    foreach (var member in e.Members)
                        results.Add(At(root, path, member, "field", "  " + SignatureOf(member)));
                    break;
                case DelegateDeclarationSyntax d when d.Identifier.ValueText == simple:
                    results.Add(At(root, path, d, "delegate", HeaderOf(d)));
                    break;
            }
        }
    }

    private static void ScanBody(List<QueryResult> results, string root, string path, SyntaxTree tree, string simple)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (IsDeclarationNode(node) && DeclName(node) == simple)
            {
                results.Add(At(root, path, node, KindOf(node), node.ToString()));
                continue;
            }
            switch (node)
            {
                case FieldDeclarationSyntax f:
                    AddFieldVars(results, root, path, f, f.Declaration, "field", f.ToString(), simple);
                    break;
                case EventFieldDeclarationSyntax ef:
                    AddFieldVars(results, root, path, ef, ef.Declaration, "event", ef.ToString(), simple);
                    break;
            }
        }
    }

    // ---- syntax helpers ----------------------------------------------------

    private static void AddFieldVars(List<QueryResult> results, string root, string path,
        SyntaxNode decl, VariableDeclarationSyntax declaration, string kind, string text, string simple)
    {
        foreach (var v in declaration.Variables)
        {
            if (v.Identifier.ValueText == simple)
                results.Add(At(root, path, v, kind, text));
        }
    }

    private static bool IsDeclarationNode(SyntaxNode n) => n is
        MethodDeclarationSyntax or PropertyDeclarationSyntax or EventDeclarationSyntax
        or ConstructorDeclarationSyntax or BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    private static string? DeclName(SyntaxNode n) => n switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        PropertyDeclarationSyntax p => p.Identifier.ValueText,
        EventDeclarationSyntax e => e.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Identifier.ValueText,
        BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
        DelegateDeclarationSyntax d => d.Identifier.ValueText,
        _ => null,
    };

    private static bool IsInvocationSite(IdentifierNameSyntax id) => id.Parent switch
    {
        // Foo()
        InvocationExpressionSyntax inv => inv.Expression == id,
        // x.Foo()
        MemberAccessExpressionSyntax ma => ma.Name == id && ma.Parent is InvocationExpressionSyntax maInv && maInv.Expression == ma,
        // x?.Foo()
        MemberBindingExpressionSyntax mb => mb.Name == id && mb.Parent is InvocationExpressionSyntax mbInv && mbInv.Expression == mb,
        _ => false,
    };

    private static string? BaseName(BaseTypeSyntax bt) => bt switch
    {
        SimpleBaseTypeSyntax s => BaseName(s.Type),
        _ => null,
    };

    private static string? BaseName(TypeSyntax type) => type switch
    {
        SimpleNameSyntax s => s.Identifier.ValueText,
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        _ => type.ToString(),
    };

    private static string HeaderOf(SyntaxNode n) => n switch
    {
        EnumDeclarationSyntax e => EnumHeader(e),
        DelegateDeclarationSyntax d => DelegateHeader(d),
        TypeDeclarationSyntax t => TypeHeader(t),
        _ => n.ToString().Trim(),
    };

    private static string TypeHeader(TypeDeclarationSyntax t)
    {
        string kind = t switch
        {
            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
            InterfaceDeclarationSyntax => "interface",
            StructDeclarationSyntax => "struct",
            _ => "class",
        };
        var name = t.Identifier.ValueText;
        if (t.TypeParameterList is not null)
            name += t.TypeParameterList.ToString();
        return $"{kind} {name}{BaseListText(t.BaseList)}";
    }

    private static string EnumHeader(EnumDeclarationSyntax e) =>
        $"enum {e.Identifier.ValueText}{BaseListText(e.BaseList)}";

    private static string DelegateHeader(DelegateDeclarationSyntax d)
    {
        var name = d.Identifier.ValueText;
        if (d.TypeParameterList is not null)
            name += d.TypeParameterList.ToString();
        var ps = string.Join(", ", d.ParameterList.Parameters);
        return $"delegate {d.ReturnType} {name}({ps})";
    }

    private static string BaseListText(BaseListSyntax? baseList)
    {
        if (baseList is null || baseList.Types.Count == 0)
            return "";
        var parts = new List<string>(baseList.Types.Count);
        foreach (var bt in baseList.Types)
            parts.Add(bt.Type.ToString());
        return " : " + string.Join(", ", parts);
    }

    private static string SignatureOf(SyntaxNode n)
    {
        switch (n)
        {
            case MethodDeclarationSyntax m:
            {
                var mods = Modifiers(m.Modifiers);
                var ps = string.Join(", ", m.ParameterList.Parameters);
                return $"{mods}{m.ReturnType} {m.Identifier.ValueText}({ps})";
            }
            case PropertyDeclarationSyntax p:
            {
                var mods = Modifiers(p.Modifiers);
                var accessors = p.AccessorList is null ? "" : " " + p.AccessorList.ToString().ReplaceLineEndings("");
                return $"{mods}{p.Type} {p.Identifier.ValueText}{accessors}";
            }
            case EventDeclarationSyntax e:
            {
                var mods = Modifiers(e.Modifiers);
                return $"{mods}event {e.Type} {e.Identifier.ValueText}";
            }
            case ConstructorDeclarationSyntax c:
            {
                var mods = Modifiers(c.Modifiers);
                var ps = string.Join(", ", c.ParameterList.Parameters);
                return $"{mods}{c.Identifier.ValueText}({ps})";
            }
            case FieldDeclarationSyntax f:
            {
                var mods = Modifiers(f.Modifiers);
                var vars = string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.ValueText));
                return $"{mods}{f.Declaration.Type} {vars}";
            }
            case EventFieldDeclarationSyntax ef:
            {
                var mods = Modifiers(ef.Modifiers);
                var vars = string.Join(", ", ef.Declaration.Variables.Select(v => v.Identifier.ValueText));
                return $"{mods}event {ef.Declaration.Type} {vars}";
            }
            case EnumMemberDeclarationSyntax em:
                return em.EqualsValue is null
                    ? em.Identifier.ValueText
                    : $"{em.Identifier.ValueText} = {em.EqualsValue.Value}";
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                return HeaderOf(n);
            default:
                return n.ToString().Trim();
        }
    }

    private static string Modifiers(SyntaxTokenList tokens) =>
        tokens.Count > 0 ? string.Join(' ', tokens.Select(t => t.Text)) + " " : "";

    private static string KindOf(SyntaxNode n) => n switch
    {
        RecordDeclarationSyntax => "record",
        ClassDeclarationSyntax => "class",
        InterfaceDeclarationSyntax => "interface",
        StructDeclarationSyntax => "struct",
        EnumDeclarationSyntax => "enum",
        DelegateDeclarationSyntax => "delegate",
        MethodDeclarationSyntax => "method",
        PropertyDeclarationSyntax => "property",
        FieldDeclarationSyntax => "field",
        EventFieldDeclarationSyntax => "event",
        EventDeclarationSyntax => "event",
        ConstructorDeclarationSyntax => "ctor",
        EnumMemberDeclarationSyntax => "field",
        _ => "decl",
    };

    private static string LineText(SyntaxNode node)
    {
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line;
        var text = node.SyntaxTree.GetText();
        if (line < 0 || line >= text.Lines.Count)
            return "";
        var s = text.Lines[line].ToString().Trim();
        return s;
    }

    private static QueryResult At(string root, string path, SyntaxNode node, string kind, string text)
    {
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var rel = Path.GetRelativePath(root, path);
        if (rel.StartsWith("..", StringComparison.Ordinal))
            rel = path;
        return new QueryResult(rel, line, kind, text);
    }

    private static IEnumerable<string> EnumerateCs(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subdirs;
            string[] csFiles;
            try
            {
                subdirs = Directory.GetDirectories(dir);
                csFiles = Directory.GetFiles(dir, "*.cs");
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var d in subdirs)
            {
                if (!IsExcluded(d))
                    stack.Push(d);
            }
            foreach (var f in csFiles)
                yield return f;
        }
    }

    private static bool IsExcluded(string dir)
    {
        foreach (var seg in ExcludedSegments)
        {
            if (dir.Contains(seg, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static List<QueryResult> Dedup(List<QueryResult> results)
    {
        var seen = new HashSet<(string, int, string)>();
        var unique = new List<QueryResult>(results.Count);
        foreach (var r in results)
        {
            if (seen.Add((r.File, r.Line, r.Text)))
                unique.Add(r);
        }
        return unique;
    }
}
