namespace MicroVM.Tests;

/// <summary>Assertions that hand back the checked value, so tests don't need the null-forgiving operator.</summary>
internal static class Require
{
    public static T NotNull<T>(T? value)
        where T : class
    {
        Assert.NotNull(value);
        return value;
    }
}
