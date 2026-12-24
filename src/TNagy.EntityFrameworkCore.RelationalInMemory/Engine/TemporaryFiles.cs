namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>SQL run against a test database must not reach the rest of the machine's files.</summary>
internal static class TemporaryFiles
{
    /// <summary>The full path, which must be under the temporary directory.</summary>
    public static string Require(string path, string statement)
    {
        var temporary = Path.GetFullPath(Path.GetTempPath());
        var full = Path.GetFullPath(path);
        return full.StartsWith(Path.TrimEndingDirectorySeparator(temporary) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new RelationalInMemoryException(
                RelationalInMemoryErrorCode.NotSupported,
                $"{statement} reads and writes files under the temporary directory only ({temporary}), not {path}.");
    }
}
