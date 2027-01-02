using System.Globalization;
using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

internal enum TokenKind
{
    Word,
    QuotedIdentifier,
    Number,
    String,
    Blob,
    Parameter,
    Symbol,
    End,
}

internal readonly record struct Token(TokenKind Kind, string Text, object? Value, int Start, int End);

/// <summary>
/// Splits SQL text into tokens, following the lexical rules of one emulated dialect: which character quotes an
/// identifier, whether backslash escapes a character in a string, and whether an empty string is NULL.
/// Keywords are returned as <see cref="TokenKind.Word"/>.
/// </summary>
internal sealed class Lexer
{
    private static readonly string[] ThreeCharSymbols = ["<=>", "<->", "<#>", "!~*", "->>", "#>>"];

    private static readonly string[] TwoCharSymbols = ["@@", "<=", ">=", "<>", "!=", "==", "||", "::", "<<", ">>", "!~", "~*", "&&", "->", "@>", "<@", "?|", "?&", "#>"];

    private readonly string _sql;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private int _pos;

    /// <summary>The largest SQLite parameter number used so far in this statement; a bare ? takes the next one.</summary>
    private int _largestParameter;

    public Lexer(string sql, RelationalInMemoryCompatibility compatibility)
    {
        _sql = sql ?? throw new ArgumentNullException(nameof(sql));
        _compatibility = compatibility;
    }

    private bool IsMySqlFamily => _compatibility is RelationalInMemoryCompatibility.MySql or RelationalInMemoryCompatibility.MariaDb
        or RelationalInMemoryCompatibility.TiDb or RelationalInMemoryCompatibility.Doris;

    /// <summary>Databricks writes backslash escapes in strings and reads a double quote as a string, as the MySQL family does.</summary>
    private bool StringsAreMySqlStyle => IsMySqlFamily || _compatibility == RelationalInMemoryCompatibility.Databricks;

    /// <summary>The character that quotes an identifier in this dialect.</summary>
    private char IdentifierQuote => _compatibility switch
    {
        RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse => '[',
        RelationalInMemoryCompatibility.Databricks => '`',
        _ when IsMySqlFamily => '`',
        _ => '"',
    };

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            var token = Next();
            tokens.Add(token);
            if (token.Kind == TokenKind.End)
            {
                return tokens;
            }
        }
    }

    private Token Next()
    {
        SkipTrivia();
        if (_pos >= _sql.Length)
        {
            return new Token(TokenKind.End, string.Empty, null, _pos, _pos);
        }

        var start = _pos;
        var c = _sql[_pos];

        // N'text' is a national string in SQL Server, Oracle and Db2; it reads the same as 'text' here.
        if ((c == 'N' || c == 'n') && _pos + 1 < _sql.Length && _sql[_pos + 1] == '\'')
        {
            _pos++;
            return ReadString(start);
        }

        if (c == '\'')
        {
            return ReadString(start);
        }

        if (c == '$' && string.Compare(_sql, _pos, "$action", 0, 7, StringComparison.OrdinalIgnoreCase) == 0)
        {
            _pos += 7;
            return new Token(TokenKind.Word, "$action", "$action", start, _pos);
        }

        // SQL Server's graph pseudo-columns, $node_id, $edge_id, $from_id and $to_id.
        if (c == '$' && Dialect.IsSqlServerFamily(_compatibility))
        {
            foreach (var pseudo in new[] { "$node_id", "$edge_id", "$from_id", "$to_id" })
            {
                if (string.Compare(_sql, _pos, pseudo, 0, pseudo.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    _pos += pseudo.Length;
                    return new Token(TokenKind.Word, pseudo, pseudo, start, _pos);
                }
            }
        }

        // PostgreSQL's dollar quoting, $$body$$ or $tag$body$tag$, and positional parameters $1.
        if (c == '$')
        {
            var close = _pos + 1;
            while (close < _sql.Length && (char.IsLetterOrDigit(_sql[close]) || _sql[close] == '_'))
            {
                close++;
            }

            if (close < _sql.Length && _sql[close] == '$' && !(close > _pos + 1 && char.IsDigit(_sql[_pos + 1])))
            {
                var tag = _sql[_pos..(close + 1)];
                var end = _sql.IndexOf(tag, close + 1, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw Error("Unterminated dollar-quoted text.", start);
                }

                var body = _sql[(close + 1)..end];
                _pos = end + tag.Length;
                return new Token(TokenKind.String, body, body, start, _pos);
            }

            if (close > _pos + 1 && _sql[(_pos + 1)..close].All(char.IsDigit))
            {
                var number = _sql[(_pos + 1)..close];
                _pos = close;
                return new Token(TokenKind.Parameter, number, number, start, _pos);
            }
        }

        // SQLite's placeholders. ? takes the number after the largest one used so far, ?NNN takes NNN, and $name is a
        // named parameter. Each is bound the same way as @name and :name, or by position for an unnamed ADO.NET parameter.
        if (c == '?' && _compatibility == RelationalInMemoryCompatibility.Sqlite)
        {
            var close = _pos + 1;
            while (close < _sql.Length && char.IsAsciiDigit(_sql[close]))
            {
                close++;
            }

            var number = _largestParameter + 1;
            if (close > _pos + 1 && !int.TryParse(_sql.AsSpan(_pos + 1, close - _pos - 1), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                throw Error("The parameter number is too large.", start);
            }

            _largestParameter = Math.Max(_largestParameter, number);
            _pos = close;
            var text = number.ToString(CultureInfo.InvariantCulture);
            return new Token(TokenKind.Parameter, text, text, start, _pos);
        }

        if (c == '$' && _compatibility == RelationalInMemoryCompatibility.Sqlite && _pos + 1 < _sql.Length
            && (char.IsLetter(_sql[_pos + 1]) || _sql[_pos + 1] == '_'))
        {
            _pos++;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                _pos++;
            }

            var name = _sql[(start + 1).._pos];
            return new Token(TokenKind.Parameter, name, name, start, _pos);
        }

        // In the MySQL family a double quote starts a string (ANSI_QUOTES is off); elsewhere it quotes an identifier.
        if (c == '"' && StringsAreMySqlStyle)
        {
            return ReadString(start, '"');
        }

        // SQL Server accepts double-quoted identifiers as well as [brackets] (QUOTED_IDENTIFIER is on by default).
        // SQLite also quotes an identifier in [brackets] and in `backticks`, as MySQL does.
        if (c == '"' || c == IdentifierQuote || (c is '[' or '`' && _compatibility == RelationalInMemoryCompatibility.Sqlite))
        {
            var text = ReadIdentifier(c);
            return new Token(TokenKind.QuotedIdentifier, text, null, start, _pos);
        }

        if ((c == 'x' || c == 'X') && _pos + 1 < _sql.Length && _sql[_pos + 1] == '\'')
        {
            _pos++;
            var hex = ReadQuoted('\'', backslashEscapes: false);
            return new Token(TokenKind.Blob, hex, Convert.FromHexString(hex), start, _pos);
        }

        // 0x... hexadecimal binary literal, as in SQL Server and MySQL. SQLite reads it as an INTEGER.
        if (c == '0' && _pos + 2 < _sql.Length && (_sql[_pos + 1] == 'x' || _sql[_pos + 1] == 'X') && Uri.IsHexDigit(_sql[_pos + 2]))
        {
            _pos += 2;
            var hexStart = _pos;
            while (_pos < _sql.Length && Uri.IsHexDigit(_sql[_pos]))
            {
                _pos++;
            }

            var hex = _sql[hexStart.._pos];
            if (_compatibility == RelationalInMemoryCompatibility.Sqlite)
            {
                return new Token(TokenKind.Number, hex, unchecked((long)ulong.Parse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture)), start, _pos);
            }

            return new Token(TokenKind.Blob, hex, Convert.FromHexString(hex.Length % 2 == 0 ? hex : "0" + hex), start, _pos);
        }

        // SQL Server's temporary table names, #name and ##name.
        var temporaryName = c == '#' && Dialect.IsSqlServerFamily(_compatibility) && _pos + 1 < _sql.Length
            && (char.IsLetter(_sql[_pos + 1]) || _sql[_pos + 1] == '_' || _sql[_pos + 1] == '#');
        if (temporaryName)
        {
            _pos++;
        }

        if (char.IsLetter(c) || c == '_' || temporaryName)
        {
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_' || _sql[_pos] == '$' || (_sql[_pos] == '#' && !(_pos + 1 < _sql.Length && _sql[_pos + 1] == '>'))))
            {
                _pos++;
            }

            return new Token(TokenKind.Word, _sql[start.._pos], null, start, _pos);
        }

        if (char.IsDigit(c) || (c == '.' && _pos + 1 < _sql.Length && char.IsDigit(_sql[_pos + 1]) && !(_pos > 0 && _sql[_pos - 1] == '.')))
        {
            return ReadNumber(start);
        }

        // SQL Server's system functions, @@ROWCOUNT and @@IDENTITY.
        if (c == '@' && _pos + 2 < _sql.Length && _sql[_pos + 1] == '@' && char.IsLetter(_sql[_pos + 2]))
        {
            _pos += 2;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                _pos++;
            }

            return new Token(TokenKind.Word, _sql[start.._pos], null, start, _pos);
        }

        if ((c == '@' || c == ':') && _pos + 1 < _sql.Length && (char.IsLetter(_sql[_pos + 1]) || _sql[_pos + 1] == '_'
            || (c == ':' && char.IsDigit(_sql[_pos + 1]) && _compatibility == RelationalInMemoryCompatibility.Oracle)))
        {
            _pos++;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                _pos++;
            }

            var name = _sql[(start + 1).._pos];
            return new Token(TokenKind.Parameter, name, name, start, _pos);
        }

        foreach (var symbol in ThreeCharSymbols)
        {
            if (string.CompareOrdinal(_sql, _pos, symbol, 0, 3) == 0)
            {
                _pos += 3;
                return new Token(TokenKind.Symbol, symbol, null, start, _pos);
            }
        }

        foreach (var symbol in TwoCharSymbols)
        {
            if (string.CompareOrdinal(_sql, _pos, symbol, 0, 2) == 0)
            {
                _pos += 2;
                return new Token(TokenKind.Symbol, symbol, null, start, _pos);
            }
        }

        // MySQL's 'user'@'host'.
        if (c == '@' && _pos + 1 < _sql.Length && _sql[_pos + 1] is '\'' or '`')
        {
            _pos++;
            return new Token(TokenKind.Symbol, "@", null, start, _pos);
        }

        if ("()+-*/%=<>,.;|&^~!#?[]:{}".Contains(c))
        {
            _pos++;
            return new Token(TokenKind.Symbol, c.ToString(), null, start, _pos);
        }

        throw Error($"Unexpected character '{c}'.", start);
    }

    /// <summary>A string literal. In Oracle an empty string is NULL; in MySQL a backslash escapes the next character.</summary>
    private Token ReadString(int start, char quote = '\'')
    {
        var text = ReadQuoted(quote, backslashEscapes: StringsAreMySqlStyle);
        var value = _compatibility == RelationalInMemoryCompatibility.Oracle && text.Length == 0 ? null : (object)text;
        return new Token(TokenKind.String, text, value, start, _pos);
    }

    private string ReadIdentifier(char open)
    {
        var close = open == '[' ? ']' : open;
        var start = _pos;
        _pos++;
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _sql.Length)
            {
                throw Error("Unterminated quoted identifier.", start);
            }

            var c = _sql[_pos];
            if (c == close)
            {
                if (_pos + 1 < _sql.Length && _sql[_pos + 1] == close)
                {
                    sb.Append(close);
                    _pos += 2;
                    continue;
                }

                _pos++;
                return sb.ToString();
            }

            sb.Append(c);
            _pos++;
        }
    }

    private Token ReadNumber(int start)
    {
        var isReal = false;
        while (_pos < _sql.Length && char.IsDigit(_sql[_pos]))
        {
            _pos++;
        }

        // "1..5" is a FOR range, not the number 1. followed by .5
        if (_pos < _sql.Length && _sql[_pos] == '.' && !(_pos + 1 < _sql.Length && _sql[_pos + 1] == '.'))
        {
            isReal = true;
            _pos++;
            while (_pos < _sql.Length && char.IsDigit(_sql[_pos]))
            {
                _pos++;
            }
        }

        if (_pos < _sql.Length && (_sql[_pos] == 'e' || _sql[_pos] == 'E'))
        {
            isReal = true;
            _pos++;
            if (_pos < _sql.Length && (_sql[_pos] == '+' || _sql[_pos] == '-'))
            {
                _pos++;
            }

            while (_pos < _sql.Length && char.IsDigit(_sql[_pos]))
            {
                _pos++;
            }
        }

        var text = _sql[start.._pos];
        // Integers stay long: a conditional expression would convert them to double, which turns 7 / 2 into 3.5.
        object value = isReal || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l)
            ? (object)double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : (object)l;

        return new Token(TokenKind.Number, text, value, start, _pos);
    }

    /// <summary>Reads a quoted run; a doubled quote character stands for one quote character.</summary>
    private string ReadQuoted(char quote, bool backslashEscapes)
    {
        var start = _pos;
        _pos++;
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _sql.Length)
            {
                throw Error("Unterminated quoted text.", start);
            }

            var c = _sql[_pos];
            if (backslashEscapes && c == '\\' && _pos + 1 < _sql.Length)
            {
                sb.Append(_sql[_pos + 1] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '0' => '\0',
                    var other => other,
                });
                _pos += 2;
                continue;
            }

            if (c == quote)
            {
                if (_pos + 1 < _sql.Length && _sql[_pos + 1] == quote)
                {
                    sb.Append(quote);
                    _pos += 2;
                    continue;
                }

                _pos++;
                return sb.ToString();
            }

            sb.Append(c);
            _pos++;
        }
    }

    private void SkipTrivia()
    {
        while (_pos < _sql.Length)
        {
            if (char.IsWhiteSpace(_sql[_pos]))
            {
                _pos++;
            }
            else if (_pos + 1 < _sql.Length && _sql[_pos] == '-' && _sql[_pos + 1] == '-')
            {
                while (_pos < _sql.Length && _sql[_pos] != '\n')
                {
                    _pos++;
                }
            }
            else if (_pos + 1 < _sql.Length && _sql[_pos] == '/' && _sql[_pos + 1] == '*')
            {
                var end = _sql.IndexOf("*/", _pos + 2, StringComparison.Ordinal);
                _pos = end < 0 ? _sql.Length : end + 2;
            }
            else
            {
                return;
            }
        }
    }

    private RelationalInMemoryException Error(string message, int position) =>
        new(RelationalInMemoryErrorCode.SyntaxError, $"{message} (at position {position})");
}
