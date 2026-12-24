namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// Renames in the stored text of a condition or a definition, token by token, so that string literals, keywords and type
/// names are left alone and the new name is quoted as the dialect quotes it.
/// </summary>
internal static class SqlText
{
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "NULL", "IS", "IN", "LIKE", "BETWEEN", "CASE", "WHEN", "THEN", "ELSE", "END", "TRUE", "FALSE",
    };

    private static readonly HashSet<string> DatePartFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEADD", "DATEDIFF", "DATEPART", "DATENAME", "DATETRUNC",
    };

    /// <summary>A condition or expression with a column renamed.</summary>
    public static string RenameColumn(string sql, string from, string to, RelationalInMemoryCompatibility compatibility)
    {
        var tokens = new Lexer(sql, compatibility).Tokenize();
        var quoted = Dialect.Quote(compatibility, to);
        var result = sql;
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            if (Names(tokens, i, from))
            {
                result = string.Concat(result.AsSpan(0, tokens[i].Start), quoted, result.AsSpan(tokens[i].End));
            }
        }

        return result;
    }

    /// <summary>A CREATE statement of a view, routine or trigger that gives the object another name.</summary>
    public static string RenameObject(string sql, string to, RelationalInMemoryCompatibility compatibility)
    {
        var tokens = new Lexer(sql, compatibility).Tokenize();
        var (first, last) = ObjectName(tokens);
        return string.Concat(sql.AsSpan(0, tokens[first].Start), Dialect.Quote(compatibility, to), sql.AsSpan(tokens[last].End));
    }

    /// <summary>A CREATE VIEW statement with the given column list.</summary>
    public static string WithViewColumns(string sql, IReadOnlyList<string> columns, RelationalInMemoryCompatibility compatibility)
    {
        var tokens = new Lexer(sql, compatibility).Tokenize();
        var (_, last) = ObjectName(tokens);
        var list = "(" + string.Join(", ", columns.Select(c => Dialect.Quote(compatibility, c))) + ")";
        var close = last + 1;
        if (tokens[close].Text != "(")
        {
            return string.Concat(sql.AsSpan(0, tokens[last].End), " ", list, sql.AsSpan(tokens[last].End));
        }

        while (tokens[close].Text != ")")
        {
            close++;
        }

        return string.Concat(sql.AsSpan(0, tokens[last + 1].Start), list, sql.AsSpan(tokens[close].End));
    }

    /// <summary>The tokens of the, possibly qualified, name a CREATE statement gives its object.</summary>
    private static (int First, int Last) ObjectName(List<Token> tokens)
    {
        var i = tokens.FindIndex(t => t.Kind == TokenKind.Word
            && t.Text.ToUpperInvariant() is "FUNCTION" or "PROCEDURE" or "PROC" or "TRIGGER" or "VIEW" or "AGGREGATE") + 1;
        if (tokens[i].Text.Equals("IF", StringComparison.OrdinalIgnoreCase) && tokens[i + 1].Text.Equals("NOT", StringComparison.OrdinalIgnoreCase))
        {
            i += 3;
        }

        var last = i;
        while (tokens[last + 1].Text == ".")
        {
            last += 2;
        }

        return (i, last);
    }

    private static bool Names(List<Token> tokens, int i, string name)
    {
        var token = tokens[i];
        if (token.Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier) || !token.Text.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (token.Kind == TokenKind.QuotedIdentifier)
        {
            return true;
        }

        var next = tokens[i + 1];
        var previous = i > 0 ? tokens[i - 1].Text : string.Empty;
        var before = i > 1 ? tokens[i - 2].Text : string.Empty;
        return !Operators.Contains(token.Text)
            // A function, a typed literal such as date '...', a cast's type, or the part of a date.
            && next.Text != "(" && next.Kind != TokenKind.String
            && previous != "::" && !previous.Equals("AS", StringComparison.OrdinalIgnoreCase)
            && !(previous == "(" && next.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase) && before.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase))
            && !(previous == "(" && DatePartFunctions.Contains(before));
    }
}
