namespace Fixture;

public class WidgetService
{
    private int _count;

    public int Count => _count;

    public async Task<int> RenderAsync(string s)
    {
        _count++;
        var first = await WarmAsync(s);
        var second = await WarmAsync(s + "!");
        return first + second;
    }

    private static Task<int> WarmAsync(string s)
    {
        return Task.FromResult(s.Length);
    }
}

// Two WidgetService type references (property type + construction) on separate
// lines so refs WidgetService pins cleanly to 3 = declaration + 2 usages.
public static class WidgetRunner
{
    public static WidgetService Default { get; } =
        new WidgetService();

    public static async Task<int> Run()
    {
        var first = await Default.RenderAsync("hi");
        var second = await Default.RenderAsync("there");
        return first + second;
    }
}
