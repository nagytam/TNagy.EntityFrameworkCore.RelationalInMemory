using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Data;

public sealed partial class RelationalInMemoryCommand
{
    /// <summary>
    /// The text the read-only, disk-full and busy-database simulations classify as a read or a write. For a command with
    /// several statements it is the first one that writes, so that a write cannot hide behind a leading SELECT. Declaring and
    /// setting variables writes nothing.
    /// </summary>
    private string ClassificationText()
    {
        var text = CommandText;
        if (_connection is not { } connection)
        {
            return text;
        }

        // Only a command that starts like a read, a variable or EXECUTE needs parsing. The others already read as writes.
        var start = text.AsSpan().TrimStart();
        var executes = start.StartsWith("EXECUTE", StringComparison.OrdinalIgnoreCase);
        var batch = Parser.SupportsBatches(connection.Compatibility)
            && (BusyDatabaseSimulation.IsReadStatement(text)
                || start.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase)
                || start.StartsWith("SET", StringComparison.OrdinalIgnoreCase));
        if (!executes && !batch)
        {
            return text;
        }

        List<(Statement Statement, string Text)> statements;
        try
        {
            // With the catalog, as execution parses it: a table variable of a table type only reads that way.
            statements = connection.Session.ParseCommand(text);
        }
        catch (RelationalInMemoryException)
        {
            // The engine reports the error when it runs the command.
            return text;
        }

        if (statements.Count == 1 && statements[0].Statement is not (DeclareStmt or SetVariableStmt or ExecutePreparedStmt))
        {
            return text;
        }

        foreach (var (statement, source) in statements)
        {
            if (statement is not (DeclareStmt or SetVariableStmt or AssignSelectStmt or TransactionStmt or NoOpStmt)
                && !(statement is ExecutePreparedStmt execute
                    ? OnlyReads(Prepared(connection, statements, execute.Name))
                    : BusyDatabaseSimulation.IsReadStatement(source)))
            {
                return source;
            }
        }

        return "SELECT";
    }

    /// <summary>The statement EXECUTE runs: one this command prepares, else one the session holds.</summary>
    private static Statement? Prepared(RelationalInMemoryConnection connection, List<(Statement Statement, string Text)> statements, string name) =>
        statements.Select(s => s.Statement).OfType<PrepareStmt>().LastOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } made
            ? made.Body
            : connection.Session.PreparedStatement(name);

    private static bool OnlyReads(Statement? statement) => statement switch
    {
        SelectStmt or SetOpStmt or ForJsonStmt or ForXmlStmt or ExplainStmt => true,
        OptionQueryStmt option => OnlyReads(option.Query),
        WithStmt with => with.Ctes.All(cte => OnlyReads(cte.Query)) && OnlyReads(with.Body),
        _ => false,
    };
}
