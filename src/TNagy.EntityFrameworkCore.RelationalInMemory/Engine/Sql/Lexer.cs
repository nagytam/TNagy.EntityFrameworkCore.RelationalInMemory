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
    private static readonly string[] ThreeCharSymbols = ["<=>", "!~*", "->>", "#>>"];

    private static readonly string[] TwoCharSymbols = ["<=", ">=", "<>", "!=", "==", "||", "::", "<<", ">>", "!~", "~*", "&&", "->", "@>", "<@", "?|", "?&", "#>"];

    private readonly string _sql;
    private readonly RelationalInMemoryCompatibility _compatibility;
    private int _pos;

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

        // In the MySQL family a double quote starts a string (ANSI_QUOTES is off); elsewhere it quotes an identifier.
        if (c == '"' && StringsAreMySqlStyle)
        {
            return ReadString(start, '"');
        }

        // SQL Server accepts double-quoted identifiers as well as [brackets] (QUOTED_IDENTIFIER is on by default).
        // SQLite also quotes an identifier in [brackets].
        if (c == '"' || c == IdentifierQuote || (c == '[' && _compatibility == RelationalInMemoryCompatibility.Sqlite))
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

        if (char.IsLetter(c) || c == '_')
        {
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_' || _sql[_pos] == '$' || _sql[_pos] == '#'))
            {
                _pos++;
            }

            return new Token(TokenKind.Word, _sql[start.._pos], null, start, _pos);
        }

        if (char.IsDigit(c) || (c == '.' && _pos + 1 < _sql.Length && char.IsDigit(_sql[_pos + 1])))
        {
            return ReadNumber(start);
        }

        if ((c == '@' || c == ':') && _pos + 1 < _sql.Length && (char.IsLetter(_sql[_pos + 1]) || _sql[_pos + 1] == '_'))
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

        if ("()+-*/%=<>,.;|&^~!#?[]".Contains(c))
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

        if (_pos < _sql.Length && _sql[_pos] == '.')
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
