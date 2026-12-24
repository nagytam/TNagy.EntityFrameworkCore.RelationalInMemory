using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;
using TNagy.EntityFrameworkCore.RelationalInMemory.Infrastructure;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Diagnostic helpers for tests and debugging: a text dump of what a context did and why it failed, and a dump of the
/// parse tree the engine builds from a piece of SQL.
/// </summary>
public static class RelationalInMemoryDiagnostics
{
    private const int MaxTreeDepth = 200;

    /// <summary>
    /// Describes the state of a context's RelationalInMemory database for a failure message: the database and its dialect,
    /// the writer lock and open transactions, the most recent recorded statements with their parameters, durations and
    /// errors, the faults injected, and any excessive-statement violations.
    /// </summary>
    /// <param name="context">The context whose connection to inspect.</param>
    /// <param name="maxStatements">How many of the most recent recorded statements to list.</param>
    /// <returns>A multi-line text, ready to append to an assertion message.</returns>
    /// <remarks>
    /// The lock state is read from the process-wide registry, so it is available only for a named database that is still
    /// alive. Statements appear only when the context was built with <c>RecordStatements()</c>, and injected faults only
    /// when it was built with <c>InjectFaults()</c>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The context does not use RelationalInMemory.</exception>
    public static string DumpFailure(DbContext context, int maxStatements = 25)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfNegative(maxStatements);

        var extension = OptionsExtensionOf(context);
        var text = new StringBuilder();

        text.AppendLine("RelationalInMemory failure dump");
        text.Append("Database: ").Append(extension.DatabaseName);
        text.AppendLine(extension.Anonymous is null ? string.Empty : " (unnamed)");
        text.Append("Compatibility: ").AppendLine(extension.Compatibility.ToString());
        text.Append("Foreign keys enforced: ").AppendLine(extension.EnforceForeignKeys ? "yes" : "no");

        AppendLocks(text, extension);
        AppendStatements(text, extension.Recorder, maxStatements);
        AppendFaults(text, extension.Faults);
        AppendViolations(text, extension.StatementCheck);

        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// Parses a SQL statement with the engine's parser and returns its parse tree as indented text, one node per line,
    /// with each node's type and its properties.
    /// </summary>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="compatibility">The dialect to parse it in.</param>
    /// <exception cref="RelationalInMemoryException">The SQL cannot be parsed, with the same error the engine would raise.</exception>
    public static string DumpParseTree(string sql, RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return RenderTree(Parser.ParseStatement(sql, compatibility));
    }

    /// <summary>
    /// Parses a standalone SQL expression, such as a check constraint or a filter, and returns its parse tree as indented text.
    /// </summary>
    /// <param name="sql">The SQL expression.</param>
    /// <param name="compatibility">The dialect to parse it in.</param>
    /// <exception cref="RelationalInMemoryException">The expression cannot be parsed.</exception>
    public static string DumpExpressionTree(string sql, RelationalInMemoryCompatibility compatibility = RelationalInMemoryCompatibility.PostgreSql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return RenderTree(Parser.ParseExpression(sql, compatibility));
    }

    private static RelationalInMemoryOptionsExtension OptionsExtensionOf(DbContext context)
    {
        var options = ((IInfrastructure<IServiceProvider>)context).Instance.GetRequiredService<IDbContextOptions>();
        return options.FindExtension<RelationalInMemoryOptionsExtension>()
            ?? throw new InvalidOperationException("The context does not use RelationalInMemory.");
    }

    private static void AppendLocks(StringBuilder text, RelationalInMemoryOptionsExtension extension)
    {
        text.AppendLine().AppendLine("Locks:");
        var state = extension.Anonymous is null ? RelationalInMemoryDatabase.InspectLocks(extension.DatabaseName) : null;
        if (state is null)
        {
            text.AppendLine("  not available: the database is unnamed or no longer alive");
            return;
        }

        text.Append("  writer lock: ").AppendLine(state.WriterLockHeld ? "held" : "free");
        text.Append("  holder: ").AppendLine(state.Holder is null ? "none" : DescribeTransaction(state.Holder));
        text.Append("  waiting writers: ").AppendLine(state.WaitingCount.ToString(CultureInfo.InvariantCulture));
        foreach (var transaction in state.Transactions)
        {
            text.Append("  transaction ").AppendLine(DescribeTransaction(transaction));
        }
    }

    private static string DescribeTransaction(OpenTransaction transaction) =>
        $"#{transaction.Id} {transaction.Isolation}, started {transaction.StartedAt:O}, savepoints {transaction.SavepointCount}"
        + (transaction.HoldsWriterLock ? ", holds writer lock" : string.Empty)
        + (transaction.WaitingForWriterLock ? ", waiting for writer lock" : string.Empty);

    private static void AppendStatements(StringBuilder text, StatementRecorder? recorder, int maxStatements)
    {
        text.AppendLine().AppendLine("Statements:");
        if (recorder is null)
        {
            text.AppendLine("  not recorded: build the context with RecordStatements()");
            return;
        }

        var statements = recorder.Statements;
        var errors = statements.Count(s => s.Error is not null);
        text.Append("  total: ").Append(statements.Count.ToString(CultureInfo.InvariantCulture))
            .Append(", failed: ").AppendLine(errors.ToString(CultureInfo.InvariantCulture));

        var first = Math.Max(0, statements.Count - maxStatements);
        if (first > 0)
        {
            text.Append("  (showing the last ").Append(maxStatements.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
        }

        for (var i = first; i < statements.Count; i++)
        {
            var statement = statements[i];
            text.Append("  #").Append((i + 1).ToString(CultureInfo.InvariantCulture))
                .Append(" at ").Append(statement.At.ToString("O", CultureInfo.InvariantCulture))
                .Append(" took ").Append(statement.Duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)).Append(" ms, rows ")
                .Append(statement.RowCount.ToString(CultureInfo.InvariantCulture));
            text.AppendLine(statement.Error is { } error ? $", error {error}" : string.Empty);

            foreach (var line in statement.Sql.Split('\n'))
            {
                text.Append("      ").AppendLine(line.TrimEnd('\r'));
            }

            foreach (var parameter in statement.Parameters)
            {
                text.Append("      ").Append(parameter.Name).Append(" = ").AppendLine(FormatValue(parameter.Value));
            }
        }
    }

    private static void AppendFaults(StringBuilder text, FaultInjector? faults)
    {
        text.AppendLine().AppendLine("Injected faults:");
        if (faults is null)
        {
            text.AppendLine("  none configured: build the context with InjectFaults()");
            return;
        }

        var log = faults.Log;
        if (log.Count == 0)
        {
            text.AppendLine("  none");
            return;
        }

        foreach (var fault in log)
        {
            var where = fault.StatementIndex is { } index
                ? $"statement #{index + 1}: {Summarise(fault.Sql)}"
                : "commit";
            text.Append("  ").Append(fault.Code).Append(" at ").AppendLine(where);
        }
    }

    private static void AppendViolations(StringBuilder text, ExcessiveStatementCheck? check)
    {
        text.AppendLine().AppendLine("Excessive statements:");
        if (check is null)
        {
            text.AppendLine("  not checked: build the context with CheckExcessiveStatements()");
            return;
        }

        var violations = check.Violations;
        if (violations.Count == 0)
        {
            text.AppendLine("  none");
            return;
        }

        foreach (var violation in violations)
        {
            text.Append("  ").AppendLine(violation.ToString());
        }
    }

    private static string Summarise(string? sql)
    {
        if (sql is null)
        {
            return string.Empty;
        }

        var singleLine = sql.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= 120 ? singleLine : string.Concat(singleLine.AsSpan(0, 117), "...");
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "NULL",
        string s => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "NULL",
    };

    private static string RenderTree(object root)
    {
        var text = new StringBuilder();
        WriteNode(text, root, depth: 0, label: null);
        return text.ToString().TrimEnd();
    }

    private static void WriteNode(StringBuilder text, object? value, int depth, string? label)
    {
        var indent = new string(' ', depth * 2);
        var prefix = label is null ? string.Empty : label + ": ";

        if (value is null)
        {
            text.Append(indent).Append(prefix).AppendLine("null");
            return;
        }

        if (IsScalar(value))
        {
            text.Append(indent).Append(prefix).AppendLine(FormatScalar(value));
            return;
        }

        if (depth >= MaxTreeDepth)
        {
            text.Append(indent).Append(prefix).AppendLine("...");
            return;
        }

        if (value is IEnumerable sequence)
        {
            var items = sequence.Cast<object?>().ToList();
            text.Append(indent).Append(prefix).Append('[').Append(items.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("]");
            foreach (var item in items)
            {
                WriteNode(text, item, depth + 1, label: null);
            }

            return;
        }

        var type = value.GetType();
        text.Append(indent).Append(prefix).AppendLine(TypeName(type));
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            WriteNode(text, property.GetValue(value), depth + 1, property.Name);
        }
    }

    private static bool IsScalar(object value)
    {
        var type = value.GetType();
        return type.IsPrimitive || type.IsEnum || value is string or decimal or Guid or DateTime or DateTimeOffset or TimeSpan;
    }

    private static string FormatScalar(object value) => value switch
    {
        string s => "\"" + s.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };

    private static string TypeName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }
}
