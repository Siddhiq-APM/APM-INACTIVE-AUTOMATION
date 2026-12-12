static class T
{
    public static void Equal<TValue>(TValue expected, TValue actual, string what)
    {
        if (!EqualityComparer<TValue>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected {expected}, got {actual}");
    }
    public static void True(bool actual, string what) { if (!actual) throw new Exception($"{what}: expected True, got False"); }
    public static void False(bool actual, string what) { if (actual) throw new Exception($"{what}: expected False, got True"); }
    public static void Null(object? actual, string what) { if (actual is not null) throw new Exception($"{what}: expected null, got {actual}"); }
    public static void NotNull(object? actual, string what) { if (actual is null) throw new Exception($"{what}: expected non-null, got null"); }
}
