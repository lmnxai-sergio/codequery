using System.Diagnostics;

namespace CodeQuery;

internal static class Program
{
    private static readonly string[] Commands =
        ["symbols", "callers", "refs", "implementors", "inheritors", "outline", "body"];

    private static async Task<int> Main(string[] args)
    {
        string? target = null;
        bool forceSyntax = false;
        bool json = false;
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-s" or "--solution":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("--solution requires a path");
                        return 2;
                    }
                    target = args[++i];
                    break;
                case "--syntax":
                    forceSyntax = true;
                    break;
                case "-j" or "--json":
                    json = true;
                    break;
                case "-h" or "--help":
                    PrintHelp();
                    return 0;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count < 2)
        {
            PrintHelp();
            return 2;
        }

        string command = positional[0].ToLowerInvariant();
        string query = string.Join(' ', positional.Skip(1)).Trim();
        if (query.Length == 0)
        {
            Console.Error.WriteLine("empty query");
            return 2;
        }
        if (!Commands.Contains(command))
        {
            Console.Error.WriteLine($"unknown command '{command}'");
            PrintHelp();
            return 2;
        }

        string? targetPath = ResolveTarget(target);
        if (targetPath is null)
        {
            Console.Error.WriteLine($"no .slnx/.sln/.csproj found in or above {Directory.GetCurrentDirectory()}");
            return 2;
        }
        var sw = Stopwatch.StartNew();

        if (!forceSyntax)
        {
            SemanticEngine? engine = null;
            try
            {
                engine = await SemanticEngine.LoadAsync(targetPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"semantic mode unavailable ({ex.Message}); falling back to syntax-only");
            }

            if (engine is not null)
            {
                try
                {
                    var results = await engine.ExecuteAsync(command, query);
                    foreach (var w in engine.Warnings)
                        Console.Error.WriteLine($"warning: {w}");
                    Console.Error.WriteLine($"semantic: {results.Count} result(s) in {sw.ElapsedMilliseconds} ms");
                    Results.Print(results, json);
                    return results.Count > 0 ? 0 : 1;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"error: {ex.Message}");
                    return 1;
                }
            }
        }

        sw.Restart();
        List<QueryResult> syntaxResults;
        try
        {
            syntaxResults = SyntaxEngine.Execute(targetPath, command, query);
            Console.Error.WriteLine($"syntax: {syntaxResults.Count} result(s) in {sw.ElapsedMilliseconds} ms");
            Results.Print(syntaxResults, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
        return syntaxResults.Count > 0 ? 0 : 1;
    }

    private static string? ResolveTarget(string? target)
    {
        if (target is not null)
            return target;

        var cwd = Directory.GetCurrentDirectory();
        var dir = cwd;
        while (true)
        {
            if (Directory.EnumerateFiles(dir, "*.slnx").Any() ||
                Directory.EnumerateFiles(dir, "*.sln").Any())
                return dir;
            var parent = Directory.GetParent(dir);
            if (parent is null)
                break;
            dir = parent.FullName;
        }

        // nothing found up the tree; a bare .csproj in the cwd is still loadable
        if (Directory.EnumerateFiles(cwd, "*.csproj").Any())
            return cwd;
        return null;
    }

    private static void PrintHelp()
    {
        Console.Error.WriteLine("""
            cq — Roslyn code query tool

            usage: cq [-s <dir|sln|csproj>] [--syntax] [--json] <command> <query>

            commands:
              symbols <name>         find type/member declarations by name
                                     (comma-separated names allowed: symbols A,B,C)
              callers <Type.Member>  find usage sites (excludes the declaration)
              refs <symbol>          all references including the declaration
              implementors <IFace>   types implementing an interface
              inheritors <Base>      types deriving from a class / extending an interface
              outline <Type>         member signatures only, no bodies
                                     (comma-separated types allowed: outline A,B)
              body <Type.Member>     full source of a member (or type declaration)

            zero-result queries print 'did you mean' suggestions on stderr; exit code is
            0 when at least one query produced results, 1 when all were empty/failed.

            options:
              -s, --solution   target solution/project/dir (default: walk up from cwd;
                               exits 2 when no .slnx/.sln/.csproj is found)
              --syntax         force syntax-only mode (skip MSBuild load)
              -j, --json       JSON on stdout (progress/diagnostics go to stderr)
            """);
    }
}
