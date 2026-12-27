namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Data changes: UPDATE and DELETE over one or several tables, row assignments, and WITH CHECK OPTION.</summary>
internal sealed partial class Parser
{
    private bool IsSqlServerSyntax => Dialect.IsSqlServerFamily(_compatibility);

    private UpdateStmt Update()
    {
        ExpectWord("UPDATE");
        var conflict = UpdateConflictAction();
        string table;
        string? alias;
        FromItems? tables = null;
        if (IsMySqlFamily)
        {
            var (first, joins) = FromAndJoins();
            table = first.Table ?? string.Empty;
            alias = first.Table is null || first.Alias == DefaultAlias(first.Table) ? null : first.Alias;
            if (joins.Count > 0 || first.Table is null)
            {
                tables = new FromItems(first, joins);
            }
        }
        else
        {
            table = Identifier();
            alias = AcceptWord("AS") ? Identifier() : null;
        }

        var index = IndexedBy();
        ExpectWord("SET");
        var qualifiers = IsMySqlFamily || IsSqlServerSyntax ? new List<string?>() : null;
        var sets = AssignmentList(qualifiers);
        var output = Output();
        var from = tables is null && AcceptWord("FROM") ? ParseFromItems() : null;
        var where = AcceptWord("WHERE") ? Expression() : null;
        var limit = RowLimitClause();

        // A qualified SET column must name the written table, unless the tables of the statement decide which that is.
        if (tables is null && qualifiers is not null && !(from is not null && NamesSource(from, alias ?? table))
            && qualifiers.Any(q => q is not null && !q.Equals(alias ?? DefaultAlias(table), StringComparison.OrdinalIgnoreCase)))
        {
            throw Error($"A SET column must belong to the updated table {table}");
        }

        return new UpdateStmt(table, alias, sets, where, output ?? Returning(), tables ?? from)
        {
            RowLimit = limit,
            IndexedBy = index,
            Joined = tables is not null,
            SetQualifiers = qualifiers,
            ConflictAction = conflict,
        };
    }

    /// <summary>SQLite's UPDATE OR IGNORE, REPLACE or ABORT, read after UPDATE. Null when the statement has none.</summary>
    private string? UpdateConflictAction()
    {
        if (!AcceptWord("OR"))
        {
            return null;
        }

        if (AcceptWord("IGNORE"))
        {
            return "IGNORE";
        }

        if (AcceptWord("REPLACE"))
        {
            return "REPLACE";
        }

        if (AcceptWord("ABORT"))
        {
            return "ABORT";
        }

        if (AcceptWord("FAIL") || AcceptWord("ROLLBACK"))
        {
            throw NotSupported("UPDATE OR FAIL and UPDATE OR ROLLBACK are not supported. Use ABORT, IGNORE or REPLACE.");
        }

        throw Error("Expected IGNORE, REPLACE or ABORT after UPDATE OR.");
    }

    private static bool NamesSource(FromItems items, string name) =>
        items.Joins.Select(j => j.Source).Prepend(items.First).Any(source =>
            name.Equals(source.Alias, StringComparison.OrdinalIgnoreCase) || name.Equals(source.Table, StringComparison.OrdinalIgnoreCase));

    private DeleteStmt Delete()
    {
        ExpectWord("DELETE");
        var from = AcceptWord("FROM");
        var targets = new List<string> { DeleteTarget() };
        while (IsMySqlFamily && AcceptSymbol(","))
        {
            targets.Add(DeleteTarget());
        }

        var table = targets[0];

        // MySQL: DELETE t1, t2 FROM tables, and DELETE FROM t1, t2 USING tables.
        if (IsMySqlFamily && (from ? AcceptWord("USING") : AcceptWord("FROM")))
        {
            var tables = ParseFromItems();
            var condition = AcceptWord("WHERE") ? Expression() : null;
            return new DeleteStmt(table, null, condition, Returning(), tables) { Targets = targets, RowLimit = RowLimitClause() };
        }

        if (targets.Count > 1)
        {
            throw Error("A DELETE from several tables needs the tables after FROM or USING");
        }

        var alias = AcceptWord("AS") ? Identifier() : null;
        var index = IndexedBy();
        var output = Output();
        var usingItems = AcceptWord("USING") || (IsSqlServerSyntax && AcceptWord("FROM")) ? ParseFromItems() : null;
        var where = AcceptWord("WHERE") ? Expression() : null;
        var limit = RowLimitClause();
        return new DeleteStmt(table, alias, where, output ?? Returning(), usingItems) { RowLimit = limit, IndexedBy = index };
    }

    /// <summary>A table named by DELETE. MySQL also allows name.* there.</summary>
    private string DeleteTarget()
    {
        var name = Identifier();
        if (IsMySqlFamily && IsSymbol(".") && IsSymbol("*", 1))
        {
            _index += 2;
        }

        return name;
    }

    /// <summary>MySQL's INSERT INTO t SET column = value, ..., after SET.</summary>
    private InsertStmt InsertSet(string table, bool ignore, bool replace)
    {
        var sets = AssignmentList();
        var upsert = Upsert();
        return new InsertStmt(
            table, sets.Select(s => s.Column).ToList(), [sets.Select(s => s.Value).ToList()], Returning(), null, upsert, ignore, replace);
    }

    /// <summary>SET (a, b) = (1, 2), ROW(1, 2) or a subquery, added to the assignments one column at a time.</summary>
    private void RowAssignment(List<(string Column, Expr Value)> sets, List<string?>? qualifiers)
    {
        if (IsMySqlFamily || IsSqlServerSyntax)
        {
            throw NotSupported($"{_compatibility} has no row assignment in SET.");
        }

        var columns = IdentifierList();
        ExpectSymbol("=");
        var value = Expression();
        for (var i = 0; i < columns.Length; i++)
        {
            qualifiers?.Add(null);
            sets.Add((columns[i], value switch
            {
                ScalarSubquery => new RowFieldExpr(value, i, columns.Length),
                RowExpr when _compatibility == RelationalInMemoryCompatibility.Oracle => throw NotSupported("Oracle assigns a row from a subquery only."),
                RowExpr row when row.Items.Count == columns.Length => row.Items[i],
                _ when columns.Length == 1 && value is not RowExpr => value,
                _ => throw Error($"SET ({string.Join(", ", columns)}) needs {columns.Length} values"),
            }));
        }
    }

    /// <summary>ROW(a, b, ...), after the word ROW.</summary>
    private RowExpr RowConstructor()
    {
        ExpectSymbol("(");
        var items = new List<Expr> { Expression() };
        while (AcceptSymbol(","))
        {
            items.Add(Expression());
        }

        ExpectSymbol(")");
        return new RowExpr(items, Explicit: true);
    }

    /// <summary>The constraint of ON CONFLICT ON CONSTRAINT name, or null when there is none.</summary>
    private string? ConflictConstraint()
    {
        if (!IsWord("ON") || !IsWord("CONSTRAINT", 1))
        {
            return null;
        }

        if (_compatibility is not (RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.CockroachDb))
        {
            throw NotSupported($"{_compatibility} has no ON CONFLICT ON CONSTRAINT.");
        }

        _index += 2;
        return Identifier();
    }

    /// <summary>WITH [CASCADED | LOCAL] CHECK OPTION after a view's query. Returns "CASCADED", "LOCAL" or null.</summary>
    private string? CheckOption()
    {
        if (!AcceptWord("WITH"))
        {
            return null;
        }

        var kind = AcceptWord("LOCAL") ? "LOCAL" : AcceptWord("CASCADED") ? "CASCADED" : null;
        if (IsSqliteSyntax || (kind is not null && (IsSqlServerSyntax || _compatibility == RelationalInMemoryCompatibility.Oracle)))
        {
            throw NotSupported($"{_compatibility} has no WITH {(kind is null ? "" : kind + " ")}CHECK OPTION.");
        }

        ExpectWord("CHECK");
        ExpectWord("OPTION");

        // Oracle names the constraint.
        if (_compatibility == RelationalInMemoryCompatibility.Oracle && AcceptWord("CONSTRAINT"))
        {
            Identifier();
        }

        return kind ?? "CASCADED";
    }
}
