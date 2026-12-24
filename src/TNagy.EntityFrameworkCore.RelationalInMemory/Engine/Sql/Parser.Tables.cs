namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>SQLite's FTS5 virtual tables, and the options that make a table append-only.</summary>
internal sealed partial class Parser
{
    private bool IsFts5Ahead()
    {
        for (var k = 2; Peek(k).Kind != TokenKind.End && !IsSymbol("(", k); k++)
        {
            if (IsWord("USING", k))
            {
                return IsWord("fts5", k + 1);
            }
        }

        return false;
    }

    /// <summary>
    /// CREATE VIRTUAL TABLE name USING fts5(column, ...), kept as a table of text columns. Options such as tokenize are read
    /// and ignored, and there is no rank column.
    /// </summary>
    private Statement Fts5Table()
    {
        var from = Peek().Start;
        _index += 2;
        var ifNotExists = AcceptIfNotExists();
        var name = Identifier();
        ExpectWord("USING");
        _index++;
        ExpectSymbol("(");
        var columns = new List<string>();
        do
        {
            var column = Identifier();
            if (AcceptSymbol("="))
            {
                Advance();
            }
            else
            {
                columns.Add(column);
                _ = AcceptWord("UNINDEXED");
            }
        }
        while (AcceptSymbol(","));
        ExpectSymbol(")");

        var table = (CreateTableStmt)ParseStatement($"CREATE TABLE {name} ({string.Join(", ", columns.Select(c => c + " text"))})", _compatibility);
        var sql = $"CREATE VIRTUAL TABLE IF NOT EXISTS {name} USING fts5({string.Join(", ", columns)})";
        return new CreateFtsStmt(table with { IfNotExists = ifNotExists }, new FtsDef(name, columns, sql));
    }

    private bool IsOracleImmutable(int startToken) =>
        _source(startToken, Peek().Start).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(word => word.Equals("IMMUTABLE", StringComparison.OrdinalIgnoreCase) || word.Equals("BLOCKCHAIN", StringComparison.OrdinalIgnoreCase));

    private bool AppendOnlyOption(int startToken) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            _source(startToken, _tokens[Math.Max(_index - 1, 0)].End),
            @"\bLEDGER\s*=\s*ON\s*\(\s*APPEND_ONLY\s*=\s*ON",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
