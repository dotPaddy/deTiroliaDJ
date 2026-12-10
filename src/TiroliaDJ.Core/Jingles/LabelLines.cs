namespace TiroliaDJ.Core.Jingles;

/// <summary>
/// Breaks the text of a jingle button into lines that fit the button. Lines break between words (and after a hyphen
/// that is already in the text). A word that is wider than the button on its own - Dutch and German have long compound
/// words - can be split at a syllable, with a hyphen at the end of the line ("Goede-" / "morgen"), never anywhere in
/// the middle of a word and never leaving a single letter behind.
/// </summary>
public static class LabelLines
{
    /// <summary>
    /// The lines, each at most <paramref name="room"/> wide as <paramref name="width"/> measures it; null when they do not
    /// fit: a word that is too wide for a line, or (with <paramref name="hyphenate"/>) one that does not fit even when it
    /// is split at its syllables.
    /// </summary>
    public static List<string>? Break(string text, Func<string, double> width, double room, bool hyphenate) =>
        Break(text, width, room, hyphenate, out _);

    /// <inheritdoc cref="Break(string, Func{string, double}, double, bool)"/>
    /// <param name="hyphens">How many words were split at a syllable (hyphens put in).</param>
    public static List<string>? Break(string text, Func<string, double> width, double room, bool hyphenate, out int hyphens)
    {
        hyphens = 0;
        var lines = new List<string>();
        string line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool glued = false;                                         // a part after a hyphen in the text: no space before it
            foreach (var piece in AfterHyphens(word))
            {
                string sep = line.Length == 0 || glued ? "" : " ";
                glued = true;
                if (width(line + sep + piece) <= room) { line += sep + piece; continue; }
                if (line.Length > 0 && width(piece) <= room) { lines.Add(line); line = piece; continue; }
                if (!hyphenate) return null;

                // too wide for a line of its own: split it at its syllables, as much on each line as fits
                string rest = piece;
                while (width(line + sep + rest) > room)
                {
                    int cut = BestBreak(rest, line + sep, width, room);
                    if (cut < 0)
                    {
                        if (line.Length == 0) return null;                   // not even its first syllable fits on a line
                        lines.Add(line); line = ""; sep = "";                // try it on a line of its own
                        continue;
                    }
                    lines.Add(line + sep + rest[..cut] + "-");
                    hyphens++;
                    line = ""; sep = ""; rest = rest[cut..];
                }
                line += sep + rest;
            }
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

    /// <summary>
    /// The furthest syllable break in <paramref name="word"/> at which the line, with a hyphen, still fits; -1 if none.
    /// A break that would leave only a short tail ("Goedemor-" / "gen") gives way to an earlier one ("Goede-" / "morgen").
    /// </summary>
    private static int BestBreak(string word, string before, Func<string, double> width, double room)
    {
        int best = -1, roomy = -1;
        foreach (int p in SyllableBreaks(word))
        {
            if (width(before + word[..p] + "-") > room) continue;
            best = p;
            if (word.Length - p >= ShortTail) roomy = p;
        }
        return roomy >= 0 ? roomy : best;
    }

    private const int ShortTail = 4;

    /// <summary>"Tirolia-Express" in its parts "Tirolia-" and "Express" (a line may break after the hyphen).</summary>
    private static IEnumerable<string> AfterHyphens(string word)
    {
        int start = 0;
        for (int i = 0; i < word.Length - 1; i++)
            if (word[i] == '-') { yield return word[start..(i + 1)]; start = i + 1; }
        yield return word[start..];
    }

    // ------------------------------------------------------------------ syllables

    private const string VowelChars = "aeiouyàáâäèéêëìíîïòóôöùúûü";

    /// <summary>Consonants that can start a syllable together (Dutch, German and English alike); any single one can.</summary>
    private static readonly HashSet<string> Onsets = new(StringComparer.Ordinal)
    {
        "bl", "br", "ch", "cl", "cr", "dr", "dw", "fl", "fr", "gl", "gr", "kl", "kn", "kr", "kw", "pf", "pl", "pr", "ph", "qu",
        "sc", "sh", "sk", "sl", "sm", "sn", "sp", "st", "sw", "th", "tr", "tw", "vl", "vr", "wr", "zw",
        "chr", "sch", "scr", "skr", "spl", "spr", "str", "thr",
    };

    private static bool IsVowel(string w, int i)
    {
        char c = char.ToLowerInvariant(w[i]);
        if (VowelChars.Contains(c)) return true;
        return c == 'j' && i > 0 && char.ToLowerInvariant(w[i - 1]) == 'i';   // Dutch "ij" is one vowel
    }

    /// <summary>
    /// Where a word may be split, as positions (the second part starts there): between two vowel groups, the consonants
    /// in between go to the second syllable as far as they can start one ("Verjaardags-groet", "Ochtend-show",
    /// "Goede-morgen"). Both parts keep at least two letters.
    /// </summary>
    public static IReadOnlyList<int> SyllableBreaks(string word)
    {
        var points = new List<int>();
        int n = word.Length, i = 0, lastVowelEnd = -1;
        while (i < n)
        {
            if (!IsVowel(word, i)) { i++; continue; }
            int start = i;
            while (i < n && IsVowel(word, i)) i++;
            if (lastVowelEnd >= 0 && start > lastVowelEnd)
            {
                bool letters = true;
                for (int k = lastVowelEnd; k < start; k++) letters &= char.IsLetter(word[k]);
                if (letters) points.Add(start - OnsetLength(word, lastVowelEnd, start));
            }
            lastVowelEnd = i;
        }
        return points.Where(p => p >= 2 && n - p >= 2 && char.IsLetter(word[p - 1]) && char.IsLetter(word[p])).ToList();
    }

    /// <summary>How many of the consonants word[from..to) start the next syllable.</summary>
    private static int OnsetLength(string word, int from, int to)
    {
        int len = to - from;
        for (int take = Math.Min(3, len); take >= 2; take--)
            if (Onsets.Contains(word.Substring(to - take, take).ToLowerInvariant())) return take;
        return 1;
    }
}
