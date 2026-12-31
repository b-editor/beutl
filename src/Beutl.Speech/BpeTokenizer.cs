using System.Text;
using System.Text.Json;

namespace Beutl.Speech;

// Tokens made by joining letters pair by pair, as SentencePiece makes them and the files of Hugging Face hold them.
internal sealed class BpeTokenizer
{
    // In place of the space in front of a word.
    public const char WordStart = '▁';
    private readonly Dictionary<string, int> _ids = [];
    private readonly Dictionary<(string, string), int> _merges = [];
    private readonly string[] _tokens;

    public BpeTokenizer(string file)
    {
        using FileStream stream = File.OpenRead(file);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement model = document.RootElement.GetProperty("model");
        foreach (JsonProperty token in model.GetProperty("vocab").EnumerateObject())
            _ids[token.Name] = token.Value.GetInt32();
        foreach (JsonElement merge in model.GetProperty("merges").EnumerateArray())
            _merges.TryAdd((merge[0].GetString()!, merge[1].GetString()!), _merges.Count);
        _tokens = new string[_ids.Values.Max() + 1];
        Array.Fill(_tokens, "");
        foreach ((string token, int id) in _ids)
            _tokens[id] = token;
    }

    public int GetId(string token) => _ids[token];

    public string GetToken(int id) => _tokens[id];

    public IEnumerable<int> Encode(string text)
    {
        var parts = new List<string>();
        foreach (Rune rune in text.EnumerateRunes())
        {
            string letter = rune.ToString();
            if (_ids.ContainsKey(letter))
                parts.Add(letter);
            else
                parts.AddRange(Encoding.UTF8.GetBytes(letter).Select(static value => $"<0x{value:X2}>"));
        }

        while (true)
        {
            (int best, int at) = (int.MaxValue, -1);
            for (int i = 1; i < parts.Count; i++)
            {
                if (_merges.TryGetValue((parts[i - 1], parts[i]), out int order) && order < best)
                    (best, at) = (order, i);
            }

            if (at < 0)
                return parts.Select(part => _ids[part]);
            parts[at - 1] += parts[at];
            parts.RemoveAt(at);
        }
    }
}
