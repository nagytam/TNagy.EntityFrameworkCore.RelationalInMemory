using System.Data;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Commands with several statements.</summary>
internal sealed partial class InMemorySession
{
    // Set when the last statement ran RETURN, which ends a batch.
    private bool _returned;

    private QueryResult ExecuteCommand(string sql, IReadOnlyDictionary<string, object?> parameters)
    {
        // The whole command is parsed first, so that a syntax error leaves nothing done.
        var statements = Parser.ParseBatch(sql, _compatibility, UserType, FindObject);
        return statements.Count == 1 ? ExecuteOne(statements[0].Statement, parameters) : ExecuteBatch(statements, parameters);
    }

    private bool _keepTableVariables;

    private void EndTableVariables()
    {
        _keepTableVariables = false;
        _temps.RemoveAll(t => t.Marker.Name.StartsWith('@'));
    }

    private QueryResult ExecuteOne(Statement statement, IReadOnlyDictionary<string, object?> parameters)
    {
        // An earlier statement of the command may have begun or ended a transaction.
        _sqliteState.HasOpenTransaction = InTransaction;
        _sqliteState.Isolation = _transaction?.Isolation ?? IsolationLevel.Unspecified;
        var result = ExecuteStatement(statement, parameters);
        _sqliteState.StatementEnded(result);
        return result;
    }

    /// <summary>The statements of a command, read with the catalog this session sees.</summary>
    internal List<(Statement Statement, string Text)> ParseCommand(string sql) => Parser.ParseBatch(sql, _compatibility, UserType, FindObject);

    internal Statement? PreparedStatement(string name) => _sqliteState.Prepared.GetValueOrDefault(name).Statement;

    private UserTypeDef? UserType(string name) => ReadCatalog().FindObject("type:" + name) as UserTypeDef;

    private object? FindObject(string key) => ReadCatalog().FindObject(key);

    /// <summary>
    /// Runs the statements in order, sharing their variables. A failing statement stops the batch. PostgreSQL runs a batch
    /// outside a transaction as one implicit transaction; the other databases commit each statement by itself.
    /// </summary>
    private QueryResult ExecuteBatch(List<(Statement Statement, string Text)> statements, IReadOnlyDictionary<string, object?> parameters)
    {
        var variables = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        var atomic = !InTransaction
            && _compatibility is RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb
                or RelationalInMemoryCompatibility.Redshift
            && !statements.Any(s => s.Statement is TransactionStmt);
        // A table variable is kept like a temporary table until the batch ends.
        _keepTableVariables = statements.Any(s => s.Statement is DeclareTableStmt);
        if (!atomic)
        {
            try
            {
                return RunBatch(statements, variables);
            }
            finally
            {
                EndTableVariables();
            }
        }

        Begin(IsolationLevel.ReadCommitted);
        _transaction!.ImmediateForeignKeys = true;
        try
        {
            var result = RunBatch(statements, variables);
            Commit();
            return result;
        }
        finally
        {
            // Does nothing after a commit.
            Rollback();
            EndTableVariables();
        }
    }

    private QueryResult RunBatch(List<(Statement Statement, string Text)> statements, Dictionary<string, object?> variables)
    {
        var results = new List<QueryResult>();
        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var assigned = false;
        long affected = 0;
        for (var i = 0; i < statements.Count; i++)
        {
            // A later statement is read again when its turn comes: an earlier one may have made a type or a package it names.
            var statement = statements.Take(i).Any(s => s.Statement is CreateTypeStmt or PackageSpecStmt)
                ? Parser.ParseStatement(statements[i].Text, _compatibility, UserType, find: FindObject)
                : statements[i].Statement;
            _returned = false;
            var result = ExecuteOne(statement, variables);
            affected += result.RowsAffected;
            if (result.Columns.Length > 0)
            {
                results.Add(result);
            }

            if (statement is DeclareStmt or SetVariableStmt or AssignSelectStmt)
            {
                assigned = true;
            }
            else if (result.Outputs is { } returned)
            {
                foreach (var (name, value) in returned)
                {
                    outputs[name] = variables[name] = value;
                }
            }

            if (_returned)
            {
                break;
            }
        }

        // An output parameter of the command takes the value the batch left in the variable of its name.
        if (assigned)
        {
            foreach (var (name, value) in variables)
            {
                outputs[name] = value;
            }
        }

        var first = results.Count > 0 ? results[0] : null;
        return new QueryResult(first?.Columns ?? QueryResult.NoColumns, first?.Rows ?? [], affected)
        {
            Decimals = first?.Decimals,
            Outputs = outputs.Count > 0 ? outputs : null,
            Following = results.Count > 1 ? results.GetRange(1, results.Count - 1) : null,
        };
    }
}
