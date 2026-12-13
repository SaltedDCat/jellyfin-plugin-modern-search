using System.Globalization;
using System.Text;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Tests")]

namespace Jellyfin.Plugin.ModernSearch;

internal static class TextKeys
{
    private static readonly Dictionary<char, string> Simplified = Load("TSCharacters");
    private static readonly Dictionary<char, string> Pinyin = Load("Pinyin");

    private static Dictionary<char, string> Load(string resource)
    {
        using var stream = typeof(TextKeys).Assembly.GetManifestResourceStream(
            $"{typeof(TextKeys).Namespace}.Data.{resource}.txt")!;
        using var reader = new StreamReader(stream);
        var map = new Dictionary<char, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length >= 3 && line[1] == '\t')
                map[line[0]] = line[2..].Split(' ')[0];
        }
        return map;
    }

    public static string Fold(string value, bool pinyin = false)
    {
        var text = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
            .Replace("ß", "ss").Normalize(NormalizationForm.FormD);
        if (pinyin) text = text.Replace("u:", "v");
        var output = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (pinyin && rune.Value == 0x308 && output.Length > 0 && output[^1] == 'u')
            {
                output[^1] = 'v';
                continue;
            }
            // Preserve voiced kana and combining marks in non-Latin scripts.
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                if (output.Length > 0 && !char.IsAsciiLetter(output[^1])) output.Append(rune.ToString());
            }
            else if (Rune.IsLetterOrDigit(rune))
            {
                if (rune.IsBmp && Simplified.TryGetValue((char)rune.Value, out var simplified))
                    output.Append(simplified);
                else if (rune.IsBmp) output.Append((char)rune.Value);
                else output.Append(rune.ToString());
            }
        }
        return output.ToString().Normalize();
    }

    public static string[] Readings(string text)
    {
        if (!text.Any(Pinyin.ContainsKey)) return [];
        var tokens = new string[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            var prev = i > 0 ? text[i - 1] : '\0';
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            tokens[i] = (prev, text[i], next) switch
            {
                (_, '重', '庆' or '生' or '启' or '返' or '来' or '复' or '逢') => "chong",
                ('音', '乐', _) or ('声', '乐', _) or (_, '乐', '队' or '器' or '章') => "yue",
                ('银', '行', _) or (_, '行', '业') => "hang",
                (_, '长', '大' or '官') or ('队' or '校', '长', _) => "zhang",
                _ => Pinyin.TryGetValue(text[i], out var reading) ? reading : text[i].ToString()
            };
        }
        return tokens;
    }

    // A cheap rejection filter. Collisions only cost an extra comparison.
    public static ulong Mask(string text)
    {
        ulong bits = 0;
        foreach (var c in text) bits |= 1UL << (c & 63);
        return bits;
    }
}

internal sealed record Query(string Raw, string Key, string PhoneticKey, string[] Words, bool Pinyin, bool Loose)
{
    public ulong Mask { get; } = TextKeys.Mask(Key);
    public ulong PhoneticMask { get; } = TextKeys.Mask(PhoneticKey);
    public static Query Parse(string input, bool pinyin = true, bool loose = true)
    {
        var raw = input.Trim();
        var words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => TextKeys.Fold(word)).Where(t => t.Length > 0).ToArray();
        var key = string.Concat(words);
        return new(raw, key, pinyin ? TextKeys.Fold(raw, true) : key, words, pinyin, loose);
    }
}

internal sealed record Title(string Raw, string Key, string[] Tokens)
{
    public static Title Create(string raw)
    {
        var key = TextKeys.Fold(raw);
        return new(raw, key, TextKeys.Readings(key));
    }

    private readonly string _full = string.Concat(Tokens);
    private readonly string _initials = new(Tokens.Select(t => t[0]).ToArray());
    private readonly ulong _mask = TextKeys.Mask(Key) | TextKeys.Mask(string.Concat(Tokens));

    public int Score(Query query)
    {
        if (query.Key.Length == 0 || ((query.Mask & _mask) != query.Mask && (query.PhoneticMask & _mask) != query.PhoneticMask)) return 0;
        if (Raw.Equals(query.Raw, StringComparison.OrdinalIgnoreCase)) return 1000;
        var term = query.Key;
        if (term == Key) return 970;
        var position = Key.IndexOf(term, StringComparison.Ordinal);
        if (position >= 0) return (position == 0 ? 880 : 810) - Math.Min(50, Key.Length - term.Length);
        term = query.PhoneticKey;
        bool phonetic = query.Pinyin && Tokens.Length > 0 && term.Length >= 2 && term.Any(char.IsAsciiLetter);
        if (phonetic)
        {
            if (_full == term) return 785;
            if (_initials == term) return 750;
            // Two letters can identify adjacent initials, but are too broad inside syllables.
            bool allowPartialPinyin = term.Length >= 3;
            if (allowPartialPinyin && _full.StartsWith(term, StringComparison.Ordinal)) return 730;
            if (_initials.StartsWith(term, StringComparison.Ordinal)) return 710;
            if (allowPartialPinyin && _full.Contains(term, StringComparison.Ordinal)) return 680;
            if (_initials.Contains(term, StringComparison.Ordinal)) return 660;
            if ((allowPartialPinyin || term.Any(c => !char.IsAscii(c))) && Mixed(term))
                return allowPartialPinyin ? 645 : 640;
        }
        if (!query.Loose) return 0;
        term = query.Key;
        if (query.Words.Length > 1 && query.Words.All(word =>
                Key.Contains(word, StringComparison.Ordinal) ||
                (phonetic && word.Length >= 2 && (_full.Contains(word, StringComparison.Ordinal)
                    || _initials.Contains(word, StringComparison.Ordinal)))))
            return 700 - Math.Min(50, Key.Length);
        if (term.Length < 3 || term.Length >= Key.Length ||
            (term.Length < 5 && term.All(char.IsAscii))) return 0;
        int matched = 0, start = 0;
        for (int i = 0; i < Key.Length; i++)
        {
            if (Key[i] != term[matched]) continue;
            if (matched == 0) start = i;
            if (++matched == term.Length)
            {
                int gaps = i + 1 - start - term.Length;
                return gaps <= Math.Min(12, term.Length * 2) ? 570 - gaps * 5 : 0;
            }
        }
        return 0;
    }

    // Each source character consumes its literal form, its initial, or one complete syllable.
    // Two rows avoid enumerating the exponential set of possible abbreviations.
    private bool Mixed(string term)
    {
        if (term.Length > 128) return false;
        Span<bool> rows = stackalloc bool[(term.Length + 1) * 2];
        rows.Clear();
        int size = term.Length + 1, current = 0;
        for (int i = 0; i < Tokens.Length; i++)
        {
            int next = size - current;
            rows.Slice(next, size).Clear();
            rows[current] = true;
            var token = Tokens[i];
            for (int j = 0; j < term.Length; j++)
            {
                if (!rows[current + j]) continue;
                if (term[j] == Key[i] || term[j] == token[0]) rows[next + j + 1] = true;
                if (token.Length > 1 && term.AsSpan(j).StartsWith(token, StringComparison.Ordinal))
                    rows[next + j + token.Length] = true;
            }
            if (rows[next + term.Length]) return true;
            current = next;
        }
        return false;
    }
}
