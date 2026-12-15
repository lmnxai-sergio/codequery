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
                Console.WriteLine($"{r.File}:{r.Line}: {r.Text}");
            }
        }
    }
}
