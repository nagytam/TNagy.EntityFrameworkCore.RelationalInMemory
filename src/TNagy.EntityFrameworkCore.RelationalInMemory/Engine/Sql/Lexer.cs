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

/// <summary>Splits SQL text into tokens. Keywords are returned as <see cref="TokenKind.Word"/>.</summary>
internal sealed class Lexer
{
    private static readonly string[] TwoCharSymbols = ["<=", ">=", "<>", "!=", "==", "||"];

    private readonly string _sql;
    private int _pos;

    public Lexer(string sql)
    {
        _sql = sql ?? throw new ArgumentNullException(nameof(sql));
    }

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

        if (c == '\'')
        {
            var text = ReadQuoted('\'');
            return new Token(TokenKind.String, text, text, start, _pos);
        }

        if (c == '"' || c == '`')
        {
            var text = ReadQuoted(c);
            return new Token(TokenKind.QuotedIdentifier, text, null, start, _pos);
        }

        if ((c == 'x' || c == 'X') && _pos + 1 < _sql.Length && _sql[_pos + 1] == '\'')
        {
            _pos++;
            var hex = ReadQuoted('\'');
            return new Token(TokenKind.Blob, hex, Convert.FromHexString(hex), start, _pos);
        }

        if (char.IsLetter(c) || c == '_')
        {
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                _pos++;
            }

            return new Token(TokenKind.Word, _sql[start.._pos], null, start, _pos);
        }

        if (char.IsDigit(c) || (c == '.' && _pos + 1 < _sql.Length && char.IsDigit(_sql[_pos + 1])))
        {
            return ReadNumber(start);
        }

        if ((c == '@' || c == ':' || c == '$') && _pos + 1 < _sql.Length && (char.IsLetter(_sql[_pos + 1]) || _sql[_pos + 1] == '_'))
        {
            _pos++;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                _pos++;
            }

            var name = _sql[(start + 1).._pos];
            return new Token(TokenKind.Parameter, name, name, start, _pos);
        }

        foreach (var symbol in TwoCharSymbols)
        {
            if (string.CompareOrdinal(_sql, _pos, symbol, 0, 2) == 0)
            {
                _pos += 2;
                return new Token(TokenKind.Symbol, symbol, null, start, _pos);
            }
        }

        if ("()+-*/%=<>,.;".Contains(c))
        {
            _pos++;
            return new Token(TokenKind.Symbol, c.ToString(), null, start, _pos);
        }

        throw Error($"Unexpected character '{c}'.", start);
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
        object value = isReal
            ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l)
                ? l
                : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

        return new Token(TokenKind.Number, text, value, start, _pos);
    }

    /// <summary>Reads a quoted run; a doubled quote character stands for one quote character.</summary>
    private string ReadQuoted(char quote)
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
