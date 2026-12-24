namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The text search configurations beyond english: simple (whole words), german and swedish (their Snowball stemmers and stop
/// words). A tsvector or tsquery made with one of them starts with an invisible private-use character that names it.
/// </summary>
internal static partial class TextSearch
{
    private const char FirstMark = '\uE001';

    private static readonly string[] Languages = ["simple", "german", "swedish"];

    private static readonly HashSet<string> GermanStopWords = Set(
        "aber alle allem allen aller alles als also am an ander andere anderem anderen anderer anderes anderm andern anderr anders "
        + "auch auf aus bei bin bis bist da damit dann der den des dem die das daß derselbe derselben denselben desselben demselben "
        + "dieselbe dieselben dasselbe dazu dein deine deinem deinen deiner deines denn derer dessen dich dir du dies diese diesem "
        + "diesen dieser dieses doch dort durch ein eine einem einen einer eines einig einige einigem einigen einiger einiges einmal "
        + "er ihn ihm es etwas euer eure eurem euren eurer eures für gegen gewesen hab habe haben hat hatte hatten hier hin hinter "
        + "ich mich mir ihr ihre ihrem ihren ihrer ihres euch im in indem ins ist jede jedem jeden jeder jedes jene jenem jenen jener "
        + "jenes jetzt kann kein keine keinem keinen keiner keines können könnte machen man manche manchem manchen mancher manches "
        + "mein meine meinem meinen meiner meines mit muss musste nach nicht nichts noch nun nur ob oder ohne sehr sein seine seinem "
        + "seinen seiner seines selbst sich sie ihnen sind so solche solchem solchen solcher solches soll sollte sondern sonst über um "
        + "und uns unsere unserem unseren unser unseres unter viel vom von vor während war waren warst was weg weil weiter welche "
        + "welchem welchen welcher welches wenn werde werden wie wieder will wir wird wirst wo wollen wollte würde würden zu zum zur "
        + "zwar zwischen");

    private static readonly HashSet<string> SwedishStopWords = Set(
        "och det att i en jag hon som han på den med var sig för så till är men ett om hade de av icke mig du henne då sin nu har inte "
        + "hans honom skulle hennes där min man ej vid kunde något från ut när efter upp vi dem vara vad över än dig kan sina här ha "
        + "mot alla under någon eller allt mycket sedan ju denna själv detta åt utan varit hur ingen mitt ni bli blev oss din dessa "
        + "några deras blir mina samma vilken er sådan vår blivit dess inom mellan sådant varför varje vilka ditt vem vilket sitta "
        + "sådana vart dina vars vårt våra ert era vilkas");

    private static HashSet<string> Set(string words) => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>The stemmer of a language: null for a stop word.</summary>
    private static Func<string, string?> StemmerOf(int language) => language switch
    {
        0 => word => word,
        1 => word => GermanStopWords.Contains(word) ? null : German(word),
        2 => word => SwedishStopWords.Contains(word) ? null : Swedish(word),
        _ => Stem,
    };

    /// <summary>The position in <see cref="Languages"/>, or -1 for english.</summary>
    private static int Configuration(string name)
    {
        var bare = name.ToLowerInvariant();
        bare = bare.StartsWith("pg_catalog.", StringComparison.Ordinal) ? bare["pg_catalog.".Length..] : bare;
        var found = Array.IndexOf(Languages, bare);
        return found >= 0 || bare == "english"
            ? found
            : throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotSupported,
                $"The text search configuration {name} is not supported. Use simple, english, german or swedish.");
    }

    private static int MarkOf(string text) =>
        text.Length > 0 && text[0] >= FirstMark && text[0] < FirstMark + Languages.Length ? text[0] - FirstMark : -1;

    /// <summary>The calls that involve a configuration other than english; false leaves them to the english code.</summary>
    private static bool TryLanguage(string name, object?[] args, out object? result)
    {
        result = null;
        if (name is "TS_MATCH" or "TS_RANK")
        {
            var (text, query) = (Text(args[0]), Text(args[1]));
            var (textMark, queryMark) = (MarkOf(text), MarkOf(query));
            if (textMark < 0 && queryMark < 0)
            {
                return false;
            }

            // A marked text is a tsvector of lexemes; a plain one is read with the default configuration, english.
            var words = textMark >= 0 ? Words(text) : Stems(text);
            var stem = StemmerOf(queryMark);
            query = queryMark >= 0 ? query[1..] : query;
            if (name == "TS_MATCH")
            {
                result = Matches(words, query, stem) ? 1L : 0L;
            }
            else
            {
                var wanted = Words(query).Select(stem).OfType<string>().Distinct().ToList();
                result = words.Count == 0 ? 0d : (double)words.Count(wanted.Contains) / words.Count;
            }

            return true;
        }

        if (args.Length != 2 || name is not ("TO_TSVECTOR" or "TO_TSQUERY" or "WEBSEARCH_TO_TSQUERY" or "PLAINTO_TSQUERY" or "PHRASETO_TSQUERY"))
        {
            return false;
        }

        var language = Configuration(Text(args[0]));
        if (language < 0)
        {
            return false;
        }

        var last = Text(args[1]);
        var stemmer = StemmerOf(language);
        result = (char)(FirstMark + language) + name switch
        {
            "TO_TSVECTOR" => string.Join(' ', Words(last).Select(stemmer).OfType<string>().Distinct().Order(StringComparer.Ordinal).Select(w => $"'{w}'")),
            // The words of a query are stemmed once, when it is matched.
            "PLAINTO_TSQUERY" => string.Join(" & ", Words(last).Where(w => stemmer(w) is not null)),
            "PHRASETO_TSQUERY" => "\"" + last + "\"",
            _ => last,
        };
        return true;
    }

    /// <summary>Where the region after the first vowel and non-vowel at or after <paramref name="start"/> begins.</summary>
    private static int Region(string word, int start, string vowels)
    {
        for (var i = start + 1; i < word.Length; i++)
        {
            if (!vowels.Contains(word[i]) && vowels.Contains(word[i - 1]))
            {
                return i + 1;
            }
        }

        return word.Length;
    }

    private static string? Longest(string word, string[] suffixes) =>
        suffixes.Where(s => word.EndsWith(s, StringComparison.Ordinal)).MaxBy(s => s.Length);

    private static string German(string input)
    {
        const string vowels = "aeiouyäöü";
        var chars = input.Replace("ß", "ss", StringComparison.Ordinal).ToCharArray();
        for (var i = 1; i < chars.Length - 1; i++)
        {
            // u and y between vowels count as consonants.
            if (chars[i] is 'u' or 'y' && vowels.Contains(chars[i - 1]) && vowels.Contains(chars[i + 1]))
            {
                chars[i] = char.ToUpperInvariant(chars[i]);
            }
        }

        var word = new string(chars);
        var r1 = Region(word, 0, vowels);
        var r2 = Region(word, r1, vowels);
        r1 = Math.Max(r1, 3);

        bool In(int region, int length) => word.Length - length >= region;
        bool Ends(string suffix) => word.EndsWith(suffix, StringComparison.Ordinal);
        void Drop(int length) => word = word[..^length];

        var first = Longest(word, ["em", "ern", "er", "e", "en", "es", "s"]);
        if (first is not null && In(r1, first.Length)
            && (first != "s" || (word.Length > 1 && "bdfghklmnrt".Contains(word[^2]))))
        {
            Drop(first.Length);
            if (first is "e" or "en" or "es" && Ends("niss"))
            {
                Drop(1);
            }
        }

        var second = Longest(word, ["en", "er", "est", "st"]);
        if (second is not null && In(r1, second.Length)
            && (second != "st" || (word.Length >= 6 && "bdfghklmnt".Contains(word[^3]))))
        {
            Drop(second.Length);
        }

        var third = Longest(word, ["end", "ung", "ig", "ik", "isch", "lich", "heit", "keit"]);
        if (third is not null && In(r2, third.Length))
        {
            var before = word[..^third.Length];
            switch (third)
            {
                case "end" or "ung":
                    Drop(third.Length);
                    if (Ends("ig") && In(r2, 2) && !word[..^2].EndsWith('e'))
                    {
                        Drop(2);
                    }

                    break;
                case "ig" or "ik" or "isch":
                    if (!before.EndsWith('e'))
                    {
                        Drop(third.Length);
                    }

                    break;
                case "lich" or "heit":
                    Drop(third.Length);
                    if ((Ends("er") || Ends("en")) && In(r1, 2))
                    {
                        Drop(2);
                    }

                    break;
                default:
                    Drop(4);
                    if (Ends("lich") && In(r2, 4))
                    {
                        Drop(4);
                    }
                    else if (Ends("ig") && In(r2, 2))
                    {
                        Drop(2);
                    }

                    break;
            }
        }

        return word.ToLowerInvariant().Replace('ä', 'a').Replace('ö', 'o').Replace('ü', 'u');
    }

    private static readonly string[] SwedishEndings =
        ("a arna erna heterna orna ad e ade ande arne are aste en anden aren heten ern ar er heter or as arnas ernas ornas es ades "
        + "andes ens arens hetens erns at andet het ast s").Split(' ');

    private static string Swedish(string word)
    {
        const string vowels = "aeiouyäåö";
        var r1 = Math.Max(Region(word, 0, vowels), 3);
        if (r1 >= word.Length)
        {
            return word;
        }

        // Every suffix is looked for inside R1.
        string? Find(string[] suffixes) => Longest(word[r1..], suffixes);

        if (Find(SwedishEndings) is { } ending && (ending != "s" || (word.Length > 1 && "bcdfghjklmnoprtvy".Contains(word[^2]))))
        {
            word = word[..^ending.Length];
        }

        if (word.Length > r1 && Find(["dd", "gd", "nn", "dt", "gt", "kt", "tt"]) is not null)
        {
            word = word[..^1];
        }

        if (word.Length > r1)
        {
            word = Find(["lig", "ig", "els", "löst", "fullt"]) switch
            {
                "löst" or "fullt" => word[..^1],
                { } suffix => word[..^suffix.Length],
                null => word,
            };
        }

        return word;
    }
}
