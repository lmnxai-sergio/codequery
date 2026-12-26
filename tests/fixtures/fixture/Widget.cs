namespace Fixture;

public interface IWidget
{
    Task<int> RenderAsync(string s);
}

// inheritors IWidget must list ITool (interface extending an interface);
// implementors IWidget must NOT list it (only class/struct implementors).
public interface ITool : IWidget
{
}

public sealed class FastWidget : IWidget
{
    // D6: field without initializer — body must return the full declaration.
    private readonly long _refreshTicks;

    public Task<int> RenderAsync(string s)
    {
        return Task.FromResult(s.Length);
    }
}
