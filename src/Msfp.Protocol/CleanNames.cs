using System.Globalization;
using System.Text;

namespace Msfp.Protocol;

// The two cleanings of a peer's text. Library names, local titles, music,
// genres, chapters and lyrics are OMLP's (base 2.1: CleanName), which keeps
// the joiners some scripts need and the flags made of tag characters. The
// names of servers and groups are MSFP's (core 9.1: CleanText), which keeps
// no invisible character: two servers' names must not differ by what nobody
// sees.
public static partial class Music
{
    // The characters CleanName keeps among the format characters: the
    // joiners, and those of a flag made of tag characters.
    private const int Zwnj = 0x200C;
    private const int Zwj = 0x200D;
    private const int Flag = 0x1F3F4; // the black flag such a flag starts with
    private const int TagFirst = 0xE0020;
    private const int TagLast = 0xE007E;
    private const int TagEnd = 0xE007F;

    // What CleanName trims of both ends.
    private static readonly char[] NameEnds = [' ', '\u200c', '\u200d'];

    /// <summary>
    /// Cleans the name of a server or a group, or another text of MSFP's
    /// own, as MSFP core section 9.1 says, cut to <paramref name="max"/>
    /// code points: each run of white space one space, other control and
    /// format characters removed, both ends trimmed, cut, and trimmed again.
    /// Text, never markup: whoever shows it escapes it.
    /// </summary>
    public static string CleanText(string s, int max)
    {
        ArgumentNullException.ThrowIfNull(s);
        var kept = TextOf(OneSpace(s).EnumerateRunes().Where(r => !Invisible(r))).Trim();
        var runes = kept.EnumerateRunes().ToList();
        return runes.Count > max ? TextOf(runes.Take(max)).Trim() : kept;
    }

    /// <summary>
    /// Cleans a name or a line of text of OMLP's as its base section 2.1
    /// says, cut to <paramref name="max"/> code points: each run of white
    /// space one space; other control and format characters removed, but the
    /// joiners (U+200C, U+200D) and the tag characters of a complete flag;
    /// spaces and joiners trimmed of both ends; cut, before a flag the cut
    /// would fall in, and trimmed again. Text, never markup: whoever shows it
    /// escapes it.
    /// </summary>
    public static string CleanName(string s, int max)
    {
        ArgumentNullException.ThrowIfNull(s);
        var input = OneSpace(s).EnumerateRunes().ToList();
        var output = new List<Rune>(input.Count);
        for (var i = 0; i < input.Count;)
        {
            if (FlagLength(input, i) is var n and > 0)
            {
                output.AddRange(input.GetRange(i, n));
                i += n;
                continue;
            }

            if (input[i].Value is Zwnj or Zwj || !Invisible(input[i]))
            {
                output.Add(input[i]);
            }

            i++;
        }

        var kept = TextOf(output).Trim(NameEnds);
        var runes = kept.EnumerateRunes().ToList();
        if (runes.Count <= max)
        {
            return kept;
        }

        var cut = 0;
        while (cut < max)
        {
            var n = FlagLength(runes, cut);
            if (n > 0 && cut + n > max)
            {
                break;
            }

            cut += Math.Max(n, 1);
        }

        return TextOf(runes.Take(cut)).Trim(NameEnds);
    }

    // How many code points the complete flag at i has: a black flag, one or
    // more tag characters, and the closing tag; 0 for none.
    private static int FlagLength(List<Rune> r, int i)
    {
        if (r[i].Value != Flag)
        {
            return 0;
        }

        var end = i + 1;
        while (end < r.Count && r[end].Value is >= TagFirst and <= TagLast)
        {
            end++;
        }

        return end == i + 1 || end == r.Count || r[end].Value != TagEnd ? 0 : end + 1 - i;
    }

    // Each run of white space one space, those of both ends none.
    private static string OneSpace(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Whether r is a control or a format character.
    private static bool Invisible(Rune r) => Rune.IsControl(r) || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format;

    private static string TextOf(IEnumerable<Rune> runes)
    {
        var b = new StringBuilder();
        foreach (var r in runes)
        {
            b.Append(r.ToString());
        }

        return b.ToString();
    }
}
