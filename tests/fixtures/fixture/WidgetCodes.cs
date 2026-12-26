namespace Fixture;

public sealed record WidgetError(int Code, string Message);

public static class WidgetCodes
{
    // D6 (with initializer): body must return the whole field declaration.
    public static readonly WidgetError NotFound = new WidgetError(1, "not found");
}
