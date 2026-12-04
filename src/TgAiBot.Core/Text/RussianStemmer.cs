namespace TgAiBot.Core.Text;

/// <summary>
/// Implementation of the Snowball Russian stemming algorithm
/// (https://snowballstem.org/algorithms/russian/stemmer.html).
/// Input must be lower case with "ё" already replaced by "е". Non-Cyrillic tokens are returned unchanged.
/// </summary>
public static class RussianStemmer
{
    private const string Vowels = "аеиоуыэюя";

    private static readonly string[] PerfectiveGerund1 = ["вшись", "вши", "в"];
    private static readonly string[] PerfectiveGerund2 = ["ившись", "ывшись", "ивши", "ывши", "ив", "ыв"];
    private static readonly string[] Reflexive = ["ся", "сь"];

    private static readonly string[] Adjective =
    [
        "ими", "ыми", "его", "ого", "ему", "ому", "ее", "ие", "ые", "ое", "ей", "ий", "ый", "ой", "ем", "им",
        "ым", "ом", "их", "ых", "ую", "юю", "ая", "яя", "ою", "ею",
    ];

    private static readonly string[] Participle1 = ["ем", "нн", "вш", "ющ", "щ"];
    private static readonly string[] Participle2 = ["ивш", "ывш", "ующ"];

    private static readonly string[] Verb1 =
    [
        "ете", "йте", "ешь", "нно", "ла", "на", "ли", "ем", "ло", "но", "ет", "ют", "ны", "ть", "й", "л", "н",
    ];

    private static readonly string[] Verb2 =
    [
        "ейте", "уйте", "ила", "ыла", "ена", "ите", "или", "ыли", "ило", "ыло", "ено", "ует", "уют", "ены",
        "ить", "ыть", "ишь", "ей", "уй", "ил", "ыл", "им", "ым", "ен", "ят", "ит", "ыт", "ую", "ю",
    ];

    private static readonly string[] Noun =
    [
        "иями", "ями", "ами", "ией", "иям", "ием", "иях", "ев", "ов", "ие", "ье", "еи", "ии", "ей", "ой", "ий",
        "ям", "ем", "ам", "ом", "ах", "ях", "ию", "ью", "ия", "ья", "а", "е", "и", "й", "о", "у", "ы", "ь",
        "ю", "я",
    ];

    private static readonly string[] Superlative = ["ейше", "ейш"];
    private static readonly string[] Derivational = ["ость", "ост"];

    public static string Stem(string word)
    {
        if (string.IsNullOrEmpty(word) || !IsCyrillic(word))
        {
            return word;
        }

        var rv = FindRv(word);
        if (rv >= word.Length)
        {
            return word;
        }

        var r2 = FindR2(word);
        var w = word;

        // Step 1
        if (!TryRemoveGroup1(ref w, rv, PerfectiveGerund1) && !TryRemove(ref w, rv, PerfectiveGerund2))
        {
            TryRemove(ref w, rv, Reflexive);

            if (TryRemoveAdjectival(ref w, rv))
            {
                // adjectival removed
            }
            else if (!TryRemoveGroup1(ref w, rv, Verb1) && !TryRemove(ref w, rv, Verb2))
            {
                TryRemove(ref w, rv, Noun);
            }
        }

        // Step 2
        if (w.Length > rv && w.EndsWith('и'))
        {
            w = w[..^1];
        }

        // Step 3: derivational ending in R2
        foreach (var suffix in Derivational)
        {
            if (w.EndsWith(suffix, StringComparison.Ordinal) && w.Length - suffix.Length >= r2)
            {
                w = w[..^suffix.Length];
                break;
            }
        }

        // Step 4
        if (w.Length - 2 >= rv && w.EndsWith("нн", StringComparison.Ordinal))
        {
            w = w[..^1];
        }
        else
        {
            var removedSuperlative = false;
            foreach (var suffix in Superlative)
            {
                if (w.EndsWith(suffix, StringComparison.Ordinal) && w.Length - suffix.Length >= rv)
                {
                    w = w[..^suffix.Length];
                    removedSuperlative = true;
                    break;
                }
            }

            if (removedSuperlative && w.Length - 2 >= rv && w.EndsWith("нн", StringComparison.Ordinal))
            {
                w = w[..^1];
            }
            else if (!removedSuperlative && w.Length > rv && w.EndsWith('ь'))
            {
                w = w[..^1];
            }
        }

        return w;
    }

    private static bool IsCyrillic(string word)
    {
        foreach (var ch in word)
        {
            if (ch is >= 'а' and <= 'я')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVowel(char c) => Vowels.Contains(c, StringComparison.Ordinal);

    private static int FindRv(string word)
    {
        for (var i = 0; i < word.Length; i++)
        {
            if (IsVowel(word[i]))
            {
                return i + 1;
            }
        }

        return word.Length;
    }

    private static int FindR1(string word, int start)
    {
        for (var i = start + 1; i < word.Length; i++)
        {
            if (!IsVowel(word[i]) && IsVowel(word[i - 1]))
            {
                return i + 1;
            }
        }

        return word.Length;
    }

    private static int FindR2(string word)
    {
        var r1 = FindR1(word, 0);
        return r1 >= word.Length ? word.Length : FindR1(word, r1);
    }

    /// <summary>Removes the longest matching suffix lying entirely in RV.</summary>
    private static bool TryRemove(ref string word, int rv, string[] suffixes)
    {
        string? best = null;
        foreach (var suffix in suffixes)
        {
            if (word.EndsWith(suffix, StringComparison.Ordinal) && word.Length - suffix.Length >= rv &&
                (best is null || suffix.Length > best.Length))
            {
                best = suffix;
            }
        }

        if (best is null)
        {
            return false;
        }

        word = word[..^best.Length];
        return true;
    }

    /// <summary>Group-1 suffixes must be preceded by "а" or "я" inside RV; that letter is kept.</summary>
    private static bool TryRemoveGroup1(ref string word, int rv, string[] suffixes)
    {
        string? best = null;
        foreach (var suffix in suffixes)
        {
            var start = word.Length - suffix.Length;
            if (word.EndsWith(suffix, StringComparison.Ordinal) && start - 1 >= rv &&
                (word[start - 1] == 'а' || word[start - 1] == 'я') &&
                (best is null || suffix.Length > best.Length))
            {
                best = suffix;
            }
        }

        if (best is null)
        {
            return false;
        }

        word = word[..^best.Length];
        return true;
    }

    private static bool TryRemoveAdjectival(ref string word, int rv)
    {
        if (!TryRemove(ref word, rv, Adjective))
        {
            return false;
        }

        if (!TryRemoveGroup1(ref word, rv, Participle1))
        {
            TryRemove(ref word, rv, Participle2);
        }

        return true;
    }
}
