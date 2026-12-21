namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// The dialect and clock that the statement on this thread runs under. The expression evaluator and the value rules are
/// static, so the session enters the scope for the duration of one statement and the rules read it from here.
/// </summary>
internal static class DialectScope
{
    [ThreadStatic]
    private static RelationalInMemoryCompatibility? _current;

    [ThreadStatic]
    private static TimeProvider? _clock;

    /// <summary>The dialect of the statement that runs on this thread. PostgreSQL when none is entered.</summary>
    public static RelationalInMemoryCompatibility Current => _current ?? RelationalInMemoryCompatibility.PostgreSql;

    /// <summary>The clock that the SQL time functions read. The system clock when none is entered.</summary>
    public static TimeProvider Clock => _clock ?? TimeProvider.System;

    /// <summary>Makes <paramref name="compatibility"/> and <paramref name="clock"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(RelationalInMemoryCompatibility compatibility, TimeProvider? clock = null)
    {
        var previous = (_current, _clock);
        _current = compatibility;
        _clock = clock;
        return new Restore(previous.Item1, previous.Item2);
    }

    private sealed class Restore(RelationalInMemoryCompatibility? previous, TimeProvider? previousClock) : IDisposable
    {
        public void Dispose()
        {
            _current = previous;
            _clock = previousClock;
        }
    }
}
