namespace Beutl.Speech;

// The sounds of a pronunciation in katakana, by the names that the phoneme model gives them.
internal static class JapanesePhonemes
{
    // The order of the model's outputs. The first one is no sound.
    public static readonly string[] Names =
    [
        "", "", "", "", "a", "i", "u", "e", "o", "I", "U", "k", "g", "s", "z", "t", "d", "n", "h", "b", "p", "m", "y", "r", "w", "f", "j",
        "v", "N", "cl", "sh", "ch", "ts", "ky", "gy", "hy", "by", "py", "my", "ny", "ry", "fy", "ty", "dy", "kw", "gw", "pau", "sil",
    ];

    private static readonly Dictionary<string, int> s_ids = Names.Select(static (name, id) => (name, id))
        .Where(static pair => pair.name.Length > 0).ToDictionary(static pair => pair.name, static pair => pair.id);
    private static readonly Dictionary<char, string[]> s_kana = CreateKana();
    // The consonant before a small ャ or ェ.
    private static readonly Dictionary<char, string> s_contracted = new()
    {
        ['キ'] = "ky",
        ['シ'] = "sh",
        ['チ'] = "ch",
        ['ニ'] = "ny",
        ['ヒ'] = "hy",
        ['ミ'] = "my",
        ['リ'] = "ry",
        ['ギ'] = "gy",
        ['ジ'] = "j",
        ['ビ'] = "by",
        ['ピ'] = "py",
        ['テ'] = "ty",
        ['デ'] = "dy",
        ['フ'] = "f",
        ['ウ'] = "w",
        ['ツ'] = "ts",
        ['ト'] = "t",
        ['ド'] = "d",
        ['ヴ'] = "v",
        ['ク'] = "kw",
        ['グ'] = "gw",
        ['イ'] = "y",
    };

    // The names of the letters, for what the dictionary does not have.
    private static readonly string[] s_letters =
    [
        "エー", "ビー", "シー", "ディー", "イー", "エフ", "ジー", "エイチ", "アイ", "ジェー", "ケー", "エル", "エム", "エヌ", "オー", "ピー",
        "キュー", "アール", "エス", "ティー", "ユー", "ブイ", "ダブリュー", "エックス", "ワイ", "ゼット",
    ];

    public static List<int> FromKana(ReadOnlySpan<char> kana)
    {
        var sounds = new List<int>();
        for (int i = 0; i < kana.Length; i++)
        {
            char character = kana[i] is >= 'ぁ' and <= 'ゖ' ? (char)(kana[i] + 0x60) : kana[i];
            char next = i + 1 < kana.Length ? kana[i + 1] : '\0';
            if (next is >= 'ぁ' and <= 'ゖ')
                next = (char)(next + 0x60);
            if (GetSmallVowel(next) is { } small && s_contracted.TryGetValue(character, out string? consonant))
            {
                // ティ and フュ are not the consonants of テュ and フィ.
                consonant = (character, small) switch { ('テ', "i") => "t", ('デ', "i") => "d", ('フ', "u") => "fy", _ => consonant };
                sounds.Add(s_ids[consonant]);
                sounds.Add(s_ids[small]);
                i++;
            }
            else if (character == 'ー')
            {
                // Longer by the same vowel.
                if (sounds.Count > 0 && Names[sounds[^1]] is "a" or "i" or "u" or "e" or "o")
                    sounds.Add(sounds[^1]);
            }
            else if (GetSmallVowel(character) is { } vowel)
            {
                sounds.Add(s_ids[vowel]);
            }
            else if (s_kana.TryGetValue(character, out string[]? names))
            {
                foreach (string name in names)
                    sounds.Add(s_ids[name]);
            }
        }

        return sounds;
    }

    // What a word without a pronunciation sounds like, as far as its characters say it.
    public static List<int> FromText(ReadOnlySpan<char> text)
    {
        var kana = new System.Text.StringBuilder();
        foreach (char character in text)
        {
            char letter = char.ToLowerInvariant(character is >= '！' and <= '～' ? (char)(character - 0xfee0) : character);
            if (letter is >= 'a' and <= 'z')
                kana.Append(s_letters[letter - 'a']);
            else
                kana.Append(character);
        }

        return FromKana(kana.ToString());
    }

    private static string? GetSmallVowel(char character) => character switch
    {
        'ァ' or 'ャ' or 'ヮ' => "a",
        'ィ' => "i",
        'ゥ' or 'ュ' => "u",
        'ェ' => "e",
        'ォ' or 'ョ' => "o",
        _ => null,
    };

    private static Dictionary<char, string[]> CreateKana()
    {
        var kana = new Dictionary<char, string[]>
        {
            ['ワ'] = ["w", "a"],
            ['ヲ'] = ["o"],
            ['ン'] = ["N"],
            ['ッ'] = ["cl"],
            ['シ'] = ["sh", "i"],
            ['ジ'] = ["j", "i"],
            ['ヂ'] = ["j", "i"],
            ['ヅ'] = ["z", "u"],
            ['チ'] = ["ch", "i"],
            ['ツ'] = ["ts", "u"],
            ['フ'] = ["f", "u"],
            ['ヴ'] = ["v", "u"],
        };
        foreach ((string consonant, string row) in new[]
                 {
                     ("", "アイウエオ"), ("k", "カキクケコ"), ("s", "サ スセソ"), ("t", "タ  テト"), ("n", "ナニヌネノ"), ("h", "ハヒ ヘホ"),
                     ("m", "マミムメモ"), ("y", "ヤ ユ ヨ"), ("r", "ラリルレロ"), ("g", "ガギグゲゴ"), ("z", "ザ ズゼゾ"), ("d", "ダ  デド"),
                     ("b", "バビブベボ"), ("p", "パピプペポ"),
                 })
        {
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i] != ' ')
                    kana[row[i]] = consonant.Length == 0 ? ["aiueo"[i].ToString()] : [consonant, "aiueo"[i].ToString()];
            }
        }

        return kana;
    }
}
