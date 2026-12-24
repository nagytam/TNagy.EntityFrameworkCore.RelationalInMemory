using System.Globalization;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>The built-in functions that read or change the server: the database, the connection, locks and counters.</summary>
internal sealed partial class Executor
{
    private bool TryServerFunction(string name, object?[] args, out object? result)
    {
        result = null;
        var dialect = DialectScope.Current;
        var postgres = dialect is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb;
        var sqlServer = Dialect.IsSqlServerFamily(dialect);
        var mySql = dialect is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
            or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris;
        var oracle = dialect == RelationalInMemoryCompatibility.Oracle;
        string Text(int i) => Convert.ToString(args[i], CultureInfo.InvariantCulture)!;

        switch (name.ToUpperInvariant())
        {
            case "@@TRANCOUNT" when sqlServer:
                result = Session.InTransaction?.Invoke() == true ? 1L : 0L;
                return true;
            case "@@SPID" when sqlServer:
                result = Session.SessionId;
                return true;
            case "@@ERROR" when sqlServer:
                result = (long)Session.LastError;
                return true;
            case "@@VERSION" when sqlServer:
                result = "Microsoft SQL Server 2022 (TNagy.EntityFrameworkCore.RelationalInMemory emulation)";
                return true;
            case "@@VERSION" when mySql:
                result = "8.4.0";
                return true;
            case "@@SERVERNAME" when sqlServer:
                result = Environment.MachineName;
                return true;
            case "CURRENT_DATABASE" when postgres && args.Length == 0:
            case "DB_NAME" when sqlServer && args.Length == 0:
            case "DATABASE" or "SCHEMA" when mySql && args.Length == 0:
                result = Session.Database?.Name;
                return true;
            case "CURRENT_SCHEMA" when postgres && args.Length == 0:
                result = "public";
                return true;
            case "SCHEMA_NAME" when sqlServer && args.Length == 0:
                result = "dbo";
                return true;
            case "SUSER_SNAME" or "SUSER_NAME" when sqlServer && args.Length == 0:
                return TrySessionFunction("SESSION_USER", [], out result);
            case "CONNECTION_ID" when mySql && args.Length == 0:
                result = Session.SessionId;
                return true;
            case "ROW_COUNT" when mySql && args.Length == 0:
                result = Session.LastRowCount;
                return true;
            case "GET_LOCK" when mySql && args.Length == 2:
                result = args[0] is null || args[1] is null ? null : GetNamedLock(Text(0), SqlValue.ToDouble(Evaluator.ToNumber(args[1]!)));
                return true;
            case "RELEASE_LOCK" or "IS_FREE_LOCK" or "IS_USED_LOCK" when mySql && args.Length == 1:
                result = args[0] is null ? null : NamedLock(name.ToUpperInvariant(), Text(0));
                return true;
            case "RELEASE_ALL_LOCKS" when mySql && args.Length == 0:
            {
                var locks = Session.Database!.NamedLocks;
                lock (locks)
                {
                    result = (long)locks.Values.Where(l => l.Owner == Session).Sum(l => l.Count);
                }

                Session.ReleaseNamedLocks();
                return true;
            }

            case "IDENT_CURRENT" when sqlServer && args.Length == 1:
                result = args[0] is not null && _catalog.Find(Text(0).Split('.')[^1].Trim('[', ']', '"')) is { } table
                    && table.Def.Columns.Any(c => c.Autoincrement)
                        ? table.Sequence
                        : null;
                return true;
            case "SETVAL" when postgres && args.Length is 2 or 3:
                if (args.Any(a => a is null))
                {
                    return true;
                }

                var value = Convert.ToInt64(args[1], CultureInfo.InvariantCulture);
                _catalog.Sequences.SetValue(Text(0), value, args.Length == 2 || SqlValue.Truth(args[2]) == true);
                result = value;
                return true;
            case "SYS_CONTEXT" when oracle && args.Length == 2:
                if (args.Any(a => a is null))
                {
                    return true;
                }

                if (!Text(0).Equals("USERENV", StringComparison.OrdinalIgnoreCase))
                {
                    throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, "SYS_CONTEXT supports the USERENV namespace only.");
                }

                switch (Text(1).ToUpperInvariant())
                {
                    case "SESSION_USER":
                        return TrySessionFunction("SESSION_USER", [], out result);
                    case "CURRENT_USER" or "CURRENT_SCHEMA":
                        return TrySessionFunction("CURRENT_USER", [], out result);
                    case "DB_NAME":
                        result = Session.Database?.Name;
                        return true;
                    case "SID":
                        result = Session.SessionId.ToString(CultureInfo.InvariantCulture);
                        return true;
                    default:
                        throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported, $"SYS_CONTEXT parameter {Text(1)} is not supported.");
                }

            default:
                return false;
        }
    }

    /// <summary>PostgreSQL's built-in settings that a session has not set.</summary>
    private static string? DefaultSetting(string name) =>
        DialectScope.Current is not (RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb)
            ? null
            : name.ToLowerInvariant() switch
            {
                "search_path" => "\"$user\", public",
                "server_version" => "17.0",
                "server_encoding" or "client_encoding" => "UTF8",
                "timezone" => "UTC",
                _ => null,
            };

    /// <summary>GET_LOCK: 1 when the lock is taken, 0 when another connection keeps it past the timeout. A negative timeout waits without limit.</summary>
    private long GetNamedLock(string name, double seconds)
    {
        var session = Session;
        var locks = session.Database!.NamedLocks;
        var deadline = seconds < 0 ? long.MaxValue : Environment.TickCount64 + (long)Math.Min(seconds * 1000, int.MaxValue);
        lock (locks)
        {
            while (true)
            {
                if (!locks.TryGetValue(name, out var held))
                {
                    locks[name] = (session, 1);
                    return 1;
                }

                if (held.Owner == session)
                {
                    locks[name] = (session, held.Count + 1);
                    return 1;
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return 0;
                }

                Monitor.Wait(locks, (int)Math.Min(remaining, 1000));
            }
        }
    }

    private long? NamedLock(string function, string name)
    {
        var locks = Session.Database!.NamedLocks;
        lock (locks)
        {
            var found = locks.TryGetValue(name, out var held);
            switch (function)
            {
                case "IS_FREE_LOCK":
                    return found ? 0 : 1;
                case "IS_USED_LOCK":
                    return found ? held.Owner.SessionId : null;
            }

            // RELEASE_LOCK: NULL when nobody holds the lock, 0 when another connection does.
            if (!found)
            {
                return null;
            }

            if (held.Owner != Session)
            {
                return 0;
            }

            if (held.Count > 1)
            {
                locks[name] = (held.Owner, held.Count - 1);
            }
            else
            {
                locks.Remove(name);
                Monitor.PulseAll(locks);
            }

            return 1;
        }
    }
}
