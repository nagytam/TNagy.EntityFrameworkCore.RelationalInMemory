using System.Globalization;
using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// A small full-text search: PostgreSQL's to_tsvector and tsquery, SQL Server's CONTAINS and FREETEXT, and MySQL's
/// MATCH ... AGAINST. Words are runs of letters and digits compared without case. PostgreSQL's functions and FREETEXT
/// stem English words and skip common stop words; CONTAINS and MATCH compare whole words. PostgreSQL's functions also
/// take the simple, german and swedish configurations.
/// </summary>
internal static partial class TextSearch
{
    [GeneratedRegex(@"[\p{L}\p{Nd}_]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"""[^""]*""|[()&|!+\-]|[\p{L}\p{Nd}_]+\*?(:\*)?")]
    private static partial Regex QueryToken();

    private static List<string> Words(string text) => Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToList();

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "for", "from", "had", "has", "have", "he", "her", "his",
        "i", "in", "is", "it", "its", "of", "on", "or", "she", "that", "the", "their", "them", "they", "this", "to", "was",
        "we", "were", "will", "with", "you",
    };

    /// <summary>The word's stem, or null for a stop word.</summary>
    private static string? Stem(string word) => StopWords.Contains(word) ? null : PorterStemmer.Stem(word);

    private static List<string> Stems(string text) => Words(text).Select(Stem).OfType<string>().ToList();

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture)!;

    public static bool TryInvoke(string name, object?[] args, out object? result)
    {
        result = null;
        if (args.Length == 0 || args.Any(a => a is null))
        {
            return true;
        }

        if (TryLanguage(name, args, out result))
        {
            return true;
        }

        // to_tsvector and the tsquery functions take an optional configuration name first; english is the default.
        var last = Text(args[^1]);
        switch (name)
        {
            case "TO_TSVECTOR":
                result = string.Join(' ', Stems(last).Distinct().Order(StringComparer.Ordinal).Select(w => $"'{w}'"));
                return true;
            case "TO_TSQUERY" or "WEBSEARCH_TO_TSQUERY":
                result = last;
                return true;
            case "PLAINTO_TSQUERY":
                result = string.Join(" & ", Stems(last));
                return true;
            case "PHRASETO_TSQUERY":
                result = "\"" + last + "\"";
                return true;
            case "TS_MATCH":
                result = Matches(Stems(Text(args[0])), last, Stem) ? 1L : 0L;
                return true;
            case "TS_RANK":
            {
                var document = Stems(Text(args[0]));
                var wanted = Stems(last).Distinct().ToList();
                result = document.Count == 0 ? 0d : (double)document.Count(wanted.Contains) / document.Count;
                return true;
            }

            case "CONTAINS" when args.Length == 2:
                result = Matches(Words(Text(args[0])), Text(args[1]).Replace(" AND ", " & ", StringComparison.OrdinalIgnoreCase)
                    .Replace(" OR ", " | ", StringComparison.OrdinalIgnoreCase).Replace("NOT ", "!", StringComparison.OrdinalIgnoreCase)) ? 1L : 0L;
                return true;
            case "FREETEXT" when args.Length == 2:
                result = Stems(Text(args[0])).Intersect(Stems(Text(args[1]))).Any() ? 1L : 0L;
                return true;
            case "MATCH_NATURAL":
            {
                // The relevance is the number of query words found.
                var document = args.Skip(1).SelectMany(a => Words(Text(a))).ToHashSet();
                result = (long)Words(Text(args[0])).Distinct().Count(document.Contains);
                return true;
            }

            case "MATCH_BOOLEAN":
            {
                var document = args.Skip(1).SelectMany(a => Words(Text(a))).ToList();
                var terms = Text(args[0]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var required = terms.Where(t => t.StartsWith('+')).All(t => Matches(document, t[1..]));
                var excluded = terms.Any(t => t.StartsWith('-') && Matches(document, t[1..]));
                var optional = terms.Where(t => t[0] is not ('+' or '-')).ToList();
                var found = optional.Count(t => Matches(document, t));
                var any = terms.Any(t => t.StartsWith('+')) || found > 0;
                result = required && !excluded && any ? 1L + found : 0L;
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>A boolean query of words, "phrases", prefixes (word:* or word*), &amp;, |, ! and parentheses.</summary>
    private static bool Matches(List<string> document, string query, Func<string, string?>? stem = null)
    {
        var tokens = QueryToken().Matches(query).Select(m => m.Value).ToList();
        var position = 0;

        bool Or()
        {
            var value = And();
            while (position < tokens.Count && tokens[position] == "|")
            {
                position++;
                value |= And();
            }

            return value;
        }

        bool And()
        {
            var value = Term();
            while (position < tokens.Count && tokens[position] is not ("|" or ")"))
            {
                if (tokens[position] == "&")
                {
                    position++;
                }

                value &= Term();
            }

            return value;
        }

        bool Term()
        {
            if (position >= tokens.Count)
            {
                throw new RelationalInMemoryException(RelationalInMemoryErrorCode.SyntaxError, $"Malformed text search query: {query}.");
            }

            var token = tokens[position++];
            if (token == "!")
            {
                return !Term();
            }

            if (token == "(")
            {
                var value = Or();
                position++;
                return value;
            }

            if (token.StartsWith('"'))
            {
                var phrase = stem is null ? Words(token) : Words(token).Select(stem).OfType<string>().ToList();
                return Enumerable.Range(0, Math.Max(0, document.Count - phrase.Count + 1))
                    .Any(i => document.Skip(i).Take(phrase.Count).SequenceEqual(phrase));
            }

            var word = token.ToLowerInvariant();
            if (word.EndsWith('*'))
            {
                return document.Any(w => w.StartsWith(word.TrimEnd('*', ':'), StringComparison.Ordinal));
            }

            // A stop word is not indexed, so it does not restrict the search.
            return stem is null ? document.Contains(word) : stem(word) is not { } root || document.Contains(root);
        }

        return tokens.Count > 0 && Or();
    }
}
