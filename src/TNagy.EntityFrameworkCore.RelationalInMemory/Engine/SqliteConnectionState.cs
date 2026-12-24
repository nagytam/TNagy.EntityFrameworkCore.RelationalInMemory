namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>
/// What SQLite keeps per connection for its change functions: the rows the last write changed, the rows changed since the
/// connection opened, and the rowid of the last insert.
/// </summary>
internal sealed partial class SqliteConnectionState
{
    public long Changes { get; set; }

    public long TotalChanges { get; set; }

    public long LastInsertRowId { get; set; }

    /// <summary>What MySQL's FOUND_ROWS() returns.</summary>
    public long FoundRows { get; set; }

    /// <summary>MySQL's user variables, which last as long as the connection.</summary>
    public Dictionary<string, object?> UserVariables { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The role statements run as; null is the superuser.</summary>
    public string? Role { get; set; }

    /// <summary>The role set by SET SESSION AUTHORIZATION, which SET ROLE returns to.</summary>
    public string? SessionRole { get; set; }

    private readonly Dictionary<string, string?> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _localSettings = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name, out bool found)
    {
        found = _localSettings.TryGetValue(name, out var value) || _settings.TryGetValue(name, out value);
        return value;
    }

    public void Set(string name, string? value, bool local)
    {
        if (!local)
        {
            _localSettings.Remove(name);
        }

        (local ? _localSettings : _settings)[name] = value;
    }

    /// <summary>What sp_set_session_context stored.</summary>
    public Dictionary<string, object?> Context { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ReadOnlyContext { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set while a backup or restore runs, which must see and write every row.</summary>
    public bool IgnoreSecurityPolicies { get; set; }

    /// <summary>SET LOCAL lasts until the transaction ends.</summary>
    public void EndTransaction() => _localSettings.Clear();

    /// <summary>Package variables, by name and the ordinal of the package body, so that replacing the body resets them.</summary>
    public Dictionary<string, object?> PackageValues { get; } = new(StringComparer.OrdinalIgnoreCase);
}
