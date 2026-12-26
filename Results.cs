using System.Text.Json;

namespace CodeQuery;

public sealed record QueryResult(string File, int Line, string Kind, string Text);

internal static class Results
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Print(IReadOnlyList<QueryResult> results, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(results, JsonOptions));
            return;
        }

        foreach (var r in results)
        {
            if (r.Text.Contains('\n'))
            {
                Console.WriteLine($"{r.File}:{r.Line} [{r.Kind}]");
                Console.WriteLine(r.Text);
            }
            else
            {
                // single-line rows keep the historical 200-char terminal trim; JSON gets the full text
                var text = r.Text.Length > 200 ? r.Text[..200] + "…" : r.Text;
                Console.WriteLine($"{r.File}:{r.Line}: {text}");
            }
        }
    }
}
