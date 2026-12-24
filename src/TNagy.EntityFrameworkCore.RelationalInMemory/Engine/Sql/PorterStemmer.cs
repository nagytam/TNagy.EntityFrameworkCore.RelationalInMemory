namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// M. F. Porter's 1980 stemming algorithm for English. PostgreSQL uses the later Snowball version, so a few words stem
/// differently there.
/// </summary>
internal static class PorterStemmer
{
    private static readonly (string Suffix, string Replacement)[] Step2 =
    [
        ("ational", "ate"), ("tional", "tion"), ("enci", "ence"), ("anci", "ance"), ("izer", "ize"), ("abli", "able"), ("alli", "al"),
        ("entli", "ent"), ("eli", "e"), ("ousli", "ous"), ("ization", "ize"), ("ation", "ate"), ("ator", "ate"), ("alism", "al"),
        ("iveness", "ive"), ("fulness", "ful"), ("ousness", "ous"), ("aliti", "al"), ("iviti", "ive"), ("biliti", "ble"),
    ];

    private static readonly (string Suffix, string Replacement)[] Step3 =
        [("icate", "ic"), ("ative", ""), ("alize", "al"), ("iciti", "ic"), ("ical", "ic"), ("ful", ""), ("ness", "")];

    private static readonly string[] Step4 =
    [
        "al", "ance", "ence", "er", "ic", "able", "ible", "ant", "ement", "ment", "ent", "ion", "ou", "ism", "ate", "iti", "ous",
        "ive", "ize",
    ];

    public static string Stem(string word)
    {
        if (word.Length <= 2 || !word.All(c => c is >= 'a' and <= 'z'))
        {
            return word;
        }

        // Step 1: plurals, -ed and -ing, and a final y.
        if (word.EndsWith("sses", StringComparison.Ordinal) || word.EndsWith("ies", StringComparison.Ordinal))
        {
            word = word[..^2];
        }
        else if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            word = word[..^1];
        }

        if (word.EndsWith("eed", StringComparison.Ordinal))
        {
            word = Measure(word[..^3]) > 0 ? word[..^1] : word;
        }
        else
        {
            var cut = word.EndsWith("ed", StringComparison.Ordinal) ? 2 : word.EndsWith("ing", StringComparison.Ordinal) ? 3 : 0;
            if (cut > 0 && HasVowel(word[..^cut]))
            {
                word = word[..^cut];
                if (word.EndsWith("at", StringComparison.Ordinal) || word.EndsWith("bl", StringComparison.Ordinal) || word.EndsWith("iz", StringComparison.Ordinal))
                {
                    word += "e";
                }
                else if (EndsDouble(word) && word[^1] is not ('l' or 's' or 'z'))
                {
                    word = word[..^1];
                }
                else if (Measure(word) == 1 && EndsShort(word))
                {
                    word += "e";
                }
            }
        }

        if (word.EndsWith('y') && HasVowel(word[..^1]))
        {
            word = word[..^1] + "i";
        }

        word = Replace(word, Step2);
        word = Replace(word, Step3);

        // Step 4: the longest matching suffix goes, when enough of the word is left.
        var suffix = Step4.Where(s => word.EndsWith(s, StringComparison.Ordinal)).MaxBy(s => s.Length);
        if (suffix is not null)
        {
            var stem = word[..^suffix.Length];
            if (Measure(stem) > 1 && (suffix != "ion" || (stem.Length > 0 && stem[^1] is 's' or 't')))
            {
                word = stem;
            }
        }

        // Step 5: a final e and a double l.
        if (word.EndsWith('e') && (Measure(word[..^1]) > 1 || (Measure(word[..^1]) == 1 && !EndsShort(word[..^1]))))
        {
            word = word[..^1];
        }

        return word.EndsWith("ll", StringComparison.Ordinal) && Measure(word) > 1 ? word[..^1] : word;
    }

    private static string Replace(string word, (string Suffix, string Replacement)[] rules)
    {
        var rule = rules.Where(r => word.EndsWith(r.Suffix, StringComparison.Ordinal)).OrderByDescending(r => r.Suffix.Length).FirstOrDefault();
        return rule.Suffix is not null && Measure(word[..^rule.Suffix.Length]) > 0 ? word[..^rule.Suffix.Length] + rule.Replacement : word;
    }

    private static bool Consonant(string word, int i) => word[i] switch
    {
        'a' or 'e' or 'i' or 'o' or 'u' => false,
        'y' => i == 0 || !Consonant(word, i - 1),
        _ => true,
    };

    /// <summary>The number of vowel-consonant sequences.</summary>
    private static int Measure(string word) =>
        Enumerable.Range(1, Math.Max(0, word.Length - 1)).Count(i => Consonant(word, i) && !Consonant(word, i - 1));

    private static bool HasVowel(string word) => Enumerable.Range(0, word.Length).Any(i => !Consonant(word, i));

    private static bool EndsDouble(string word) => word.Length > 1 && word[^1] == word[^2] && Consonant(word, word.Length - 1);

    private static bool EndsShort(string word) =>
        word.Length > 2 && Consonant(word, word.Length - 3) && !Consonant(word, word.Length - 2) && Consonant(word, word.Length - 1)
        && word[^1] is not ('w' or 'x' or 'y');
}
