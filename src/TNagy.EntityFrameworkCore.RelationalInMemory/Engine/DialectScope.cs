namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The dialect that the statement on this thread runs under. The expression evaluator and the value rules are
/// static, so the session enters the scope for the duration of one statement and the rules read it from here.
/// </summary>
internal static class DialectScope
{
    [ThreadStatic]
    private static RelationalInMemoryCompatibility? _current;

    /// <summary>The dialect of the statement that runs on this thread. PostgreSQL when none is entered.</summary>
    public static RelationalInMemoryCompatibility Current => _current ?? RelationalInMemoryCompatibility.PostgreSql;

    /// <summary>Makes <paramref name="compatibility"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(RelationalInMemoryCompatibility compatibility)
    {
        var previous = _current;
        _current = compatibility;
        return new Restore(previous);
    }

    private sealed class Restore(RelationalInMemoryCompatibility? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }
}
