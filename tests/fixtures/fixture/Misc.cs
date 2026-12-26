namespace Fixture;

// Declared but never referenced anywhere: refs UnusedThing must return exactly
// the declaration (exit 0) — distinguishing declared-unused from nonexistent.
public class UnusedThing
{
}

// D5: the declaration line exceeds 200 characters. JSON output must carry the
// full line (the unique zzTailMarker token near the end proves no truncation);
// human-readable output may truncate.
public sealed class LongSignature
{
    public static async Task<int> ComputeCombinedWidgetScoreAsync(string alpha, string beta, string gamma, string delta, string epsilon, string zeta, string eta, string theta, string iota, string kappa, string lambda, string zzTailMarker)
    {
        return alpha.Length + beta.Length;
    }
}
