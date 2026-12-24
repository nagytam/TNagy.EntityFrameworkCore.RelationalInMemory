namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Command texts that hold several statements.</summary>
internal sealed partial class Parser
{
    /// <summary>The words that may start the next statement of a T-SQL batch written without a semicolon.</summary>
    private static readonly HashSet<string> BatchWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "DECLARE", "SET", "IF", "WHILE", "BEGIN", "EXEC", "EXECUTE", "PRINT",
        "CREATE", "DROP", "ALTER", "TRUNCATE", "COMMIT", "ROLLBACK", "RAISERROR", "RETURN",
        "OPEN", "FETCH", "CLOSE", "DEALLOCATE", "THROW", "MERGE", "WAITFOR", "BREAK", "CONTINUE", "DBCC", "USE",
    };

    // Where the current statement of a batch starts in the text.
    private int _statementStart;

    /// <summary>
    /// Whether one command may hold several statements. Databases whose clients send one statement at a time, such as
    /// Oracle, Db2, Derby and Firebird, keep refusing a second one.
    /// </summary>
    public static bool SupportsBatches(RelationalInMemoryCompatibility compatibility) => compatibility is
        RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb or RelationalInMemoryCompatibility.Redshift
        or RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Sybase
        or RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb or RelationalInMemoryCompatibility.TiDb
        or RelationalInMemoryCompatibility.Doris or RelationalInMemoryCompatibility.Sqlite or RelationalInMemoryCompatibility.DuckDb
        or RelationalInMemoryCompatibility.H2 or RelationalInMemoryCompatibility.Snowflake or RelationalInMemoryCompatibility.Teradata;

    private static bool IsTransactSql(RelationalInMemoryCompatibility compatibility) =>
        Dialect.IsSqlServerFamily(compatibility) || compatibility == RelationalInMemoryCompatibility.Sybase;

    private bool StartsNextBatchStatement() =>
        IsTransactSql(_compatibility) && Peek().Kind == TokenKind.Word && BatchWords.Contains(Peek().Text);

    /// <summary>
    /// Parses every statement of a command, each with the text it was written as. Statements are separated by semicolons;
    /// T-SQL may leave them out.
    /// </summary>
    public static List<(Statement Statement, string Text)> ParseBatch(
        string sql,
        RelationalInMemoryCompatibility compatibility,
        Func<string, UserTypeDef?>? userTypes = null,
        Func<string, object?>? find = null)
    {
        if (!SupportsBatches(compatibility))
        {
            return [(ParseStatement(sql, compatibility, userTypes, find: find), sql)];
        }

        // Types made earlier in the batch are not in the catalog yet, so they are remembered here.
        var made = new Dictionary<string, UserTypeDef>(StringComparer.OrdinalIgnoreCase);
        var parser = new Parser(sql, compatibility)
        {
            _userTypes = name => made.GetValueOrDefault(name) ?? userTypes?.Invoke(name),
            _find = find,
        };
        var statements = new List<(Statement, string)>();
        do
        {
            while (statements.Count > 0 && parser.AcceptSymbol(";"))
            {
            }

            if (statements.Count > 0 && parser.Peek().Kind == TokenKind.End)
            {
                break;
            }

            parser.ResetStatementState();
            parser._statementStart = parser.Peek().Start;
            var statement = parser.Finish(parser.StatementOptions(parser.Statement()));
            statements.Add((statement, sql[parser._statementStart..parser._tokens[parser._index - 1].End]));
            if (statement is CreateTypeStmt type)
            {
                made[type.Definition.Name] = type.Definition;
            }

            if (!parser.IsSymbol(";") && !parser.StartsNextBatchStatement())
            {
                parser.ExpectEnd();
            }
        }
        while (parser.Peek().Kind != TokenKind.End);

        // SQL Server makes the rest of the batch part of a procedure or trigger, which this parser does not read that way.
        if (statements.Count > 1 && IsTransactSql(compatibility)
            && statements.Any(s => s.Item1 is CreateProcedureStmt or CreateTriggerStmt))
        {
            throw NotSupported("CREATE PROCEDURE and CREATE TRIGGER must be the only statement of the command.");
        }

        // A single statement keeps its whole text, comments included.
        return statements.Count == 1 ? [(statements[0].Item1, sql)] : statements;
    }

    /// <summary>Forgets what one statement of a batch declared or noted, so that it does not change how the next one reads.</summary>
    private void ResetStatementState()
    {
        _selectInto = null;
        _intoVariables = null;
        _outputInto = null;
        _variables.Clear();
        _records.Clear();
        _cursors.Clear();
        _collectionTypes.Clear();
        _collections.Clear();
    }
}
