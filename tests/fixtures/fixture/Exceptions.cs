namespace Fixture;

public class WidgetException : Exception
{
    public WidgetException(string code)
    {
        Code = code;
    }

    public string Code { get; }
}

// A2 known issue: the base list sits on the line after the primary-constructor
// declaration, so syntax-mode inheritors misses this class as a derived type.
// Semantic inheritors WidgetException must still return it (expected: 1).
public sealed class TimeoutWidgetException(string code)
    : WidgetException(code)
{
}

public sealed class CheapWidgetException : Exception
{
}
