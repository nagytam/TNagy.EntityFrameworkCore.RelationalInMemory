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
        if (_connection is not { } connection || !Parser.SupportsBatches(connection.Compatibility))
        {
            return text;
        }

        // A command that already reads as a write, and does not start with a variable, needs no parsing.
        var start = text.AsSpan().TrimStart();
        if (!BusyDatabaseSimulation.IsReadStatement(text)
            && !start.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) && !start.StartsWith("SET", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        List<(Statement Statement, string Text)> statements;
        try
        {
            statements = Parser.ParseBatch(text, connection.Compatibility);
        }
        catch (RelationalInMemoryException)
        {
            // The engine reports the error when it runs the command.
            return text;
        }

        if (statements.Count == 1 && statements[0].Statement is not (DeclareStmt or SetVariableStmt))
        {
            return text;
        }

        foreach (var (statement, source) in statements)
        {
            if (statement is not (DeclareStmt or SetVariableStmt or AssignSelectStmt or TransactionStmt or NoOpStmt)
                && !BusyDatabaseSimulation.IsReadStatement(source))
            {
                return source;
            }
        }

        return "SELECT";
    }
}
