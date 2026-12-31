using System.Buffers;
using System.Text;

namespace Beutl.Speech;

// Puts the tokens of a recognizer together. Characters that have no token of their own come as the bytes of UTF-8, such as <0xE6>.
internal sealed class TokenText
{
    private readonly List<string> _pieces = [];
    private readonly ArrayBufferWriter<byte> _bytes = new();

    // The text of each token, with a space in front of a word where the language has spaces.
    public IReadOnlyList<string> Pieces
    {
        get
        {
            Flush();
            return _pieces;
        }
    }

    public void Append(string token)
    {
        if (token is ['<', '0', 'x', _, _, '>'])
        {
            _bytes.Write([Convert.ToByte(token[3..5], 16)]);
            return;
        }

        Flush();
        if (!token.StartsWith('<'))
            _pieces.Add(token.Replace(BpeTokenizer.WordStart, ' '));
    }

    public override string ToString() => string.Concat(Pieces).Trim();

    private void Flush()
    {
        if (_bytes.WrittenCount == 0)
            return;
        _pieces.Add(Encoding.UTF8.GetString(_bytes.WrittenSpan));
        _bytes.Clear();
    }
}
