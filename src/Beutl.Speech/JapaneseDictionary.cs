using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace Beutl.Speech;

// One entry of a sentence. Start and Length count the characters of the sentence.
internal readonly record struct JapaneseMorpheme(int Start, int Length, string PartOfSpeech, string Detail, string? Pronunciation);

// Splits a sentence into words, and says how each is pronounced, with a dictionary in the format of MeCab, such as the one that Open JTalk
// publishes. This reads the files that MeCab's compiler makes: a double array to look words up, the cost of each, and the cost of one after
// another. The cheapest way through the sentence wins.
internal sealed unsafe class JapaneseDictionary : IDisposable
{
    public const string WordsFile = "sys.dic";
    public const string UnknownFile = "unk.dic";
    public const string CostsFile = "matrix.bin";
    public const string CharactersFile = "char.bin";
    private const int MaximumUnknownLength = 24;
    private const int PronunciationColumn = 8;
    private readonly WordFile _words;
    private readonly WordFile _unknown;
    private readonly short[] _costs;
    private readonly int _rightSize;
    private readonly uint[] _characters;
    private readonly (int First, int Count)[] _unknownByCategory;

    public JapaneseDictionary(string directory)
    {
        byte[] matrix = File.ReadAllBytes(Path.Combine(directory, CostsFile));
        _rightSize = BinaryPrimitives.ReadUInt16LittleEndian(matrix);
        _costs = MemoryMarshal.Cast<byte, short>(matrix.AsSpan(4)).ToArray();

        byte[] characters = File.ReadAllBytes(Path.Combine(directory, CharactersFile));
        int categories = (int)BinaryPrimitives.ReadUInt32LittleEndian(characters);
        _characters = MemoryMarshal.Cast<byte, uint>(characters.AsSpan(4 + categories * 32)).ToArray();

        _words = new WordFile(Path.Combine(directory, WordsFile));
        _unknown = new WordFile(Path.Combine(directory, UnknownFile));
        _unknownByCategory = new (int, int)[categories];
        for (int i = 0; i < categories; i++)
        {
            ReadOnlySpan<byte> name = characters.AsSpan(4 + i * 32, 32);
            _unknownByCategory[i] = _unknown.Find(name[..name.IndexOf((byte)0)]);
        }
    }

    public void Dispose()
    {
        _words.Dispose();
        _unknown.Dispose();
    }

    public List<JapaneseMorpheme> Split(string sentence)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(sentence);
        // Where each character begins, and which character begins at a byte.
        var offsets = new int[sentence.Length + 1];
        var characterAt = new int[bytes.Length + 1];
        Array.Fill(characterAt, -1);
        for (int i = 0, at = 0; i <= sentence.Length; i++)
        {
            offsets[i] = at;
            characterAt[at] = i;
            if (i == sentence.Length)
                break;
            if (char.IsHighSurrogate(sentence[i]) && i + 1 < sentence.Length)
            {
                at += 4;
                offsets[++i] = at;
            }
            else
            {
                at += Encoding.UTF8.GetByteCount(sentence.AsSpan(i, 1));
            }
        }

        var ending = new List<Node>?[sentence.Length + 1];
        ending[0] = [new Node(null, 0, 0, 0, null, 0, 0)];
        for (int start = 0; start < sentence.Length; start++)
        {
            if (ending[start] is not { } before)
                continue;
            int found = AddKnown(bytes, offsets[start], start, characterAt, before, ending);
            AddUnknown(sentence, start, found > 0, before, ending);
        }

        var result = new List<JapaneseMorpheme>();
        Node? last = null;
        long best = long.MaxValue;
        foreach (Node node in ending[sentence.Length] ?? [])
        {
            long cost = node.Cost + Connect(node.Right, 0);
            if (cost < best)
                (best, last) = (cost, node);
        }

        for (Node? node = last; node?.Source != null; node = node.Previous)
        {
            string[] columns = node.Source.GetFeature(node.Entry).Split(',');
            string? pronunciation = columns.Length > PronunciationColumn && columns[PronunciationColumn] != "*"
                ? columns[PronunciationColumn].Replace("’", "", StringComparison.Ordinal)
                : null;
            result.Add(new JapaneseMorpheme(
                node.Start, node.End - node.Start, columns[0], columns.Length > 1 ? columns[1] : "", pronunciation));
        }

        result.Reverse();
        return result;
    }

    private int AddKnown(byte[] bytes, int offset, int start, int[] characterAt, List<Node> before, List<Node>?[] ending)
    {
        int found = 0;
        foreach ((int length, int first, int count) in _words.FindPrefixes(bytes.AsSpan(offset)))
        {
            int end = characterAt[offset + length];
            if (end < 0)
                continue;
            for (int i = 0; i < count; i++)
                Add(_words, first + i, start, end, before, ending);
            found += count;
        }

        return found;
    }

    // What the dictionary does not have, by the kind of its characters.
    private void AddUnknown(string sentence, int start, bool hasKnown, List<Node> before, List<Node>?[] ending)
    {
        uint info = GetCharacter(sentence[start]);
        bool invokes = (info >> 31) != 0;
        if (hasKnown && !invokes)
            return;

        (int first, int count) = _unknownByCategory[(info >> 18) & 0xff];
        bool groups = ((info >> 30) & 1) != 0;
        int longest = 1;
        int limit = Math.Min(sentence.Length - start, MaximumUnknownLength);
        while (longest < limit && (GetCharacter(sentence[start + longest]) & info & 0x3ffff) != 0)
            longest++;
        int single = (int)((info >> 26) & 0xf);
        if (groups)
            AddAll(longest);
        for (int length = 1; length <= single && length <= longest; length++)
        {
            if (!groups || length != longest)
                AddAll(length);
        }

        if (!groups && single == 0)
            AddAll(1);

        void AddAll(int length)
        {
            for (int i = 0; i < count; i++)
                Add(_unknown, first + i, start, start + length, before, ending);
        }
    }

    private uint GetCharacter(char character) => character < _characters.Length ? _characters[character] : _characters[0];

    private void Add(WordFile source, int entry, int start, int end, List<Node> before, List<Node>?[] ending)
    {
        (ushort left, ushort right, short word) = source.GetCosts(entry);
        Node? best = null;
        long cost = long.MaxValue;
        foreach (Node node in before)
        {
            long total = node.Cost + Connect(node.Right, left);
            if (total < cost)
                (cost, best) = (total, node);
        }

        (ending[end] ??= []).Add(new Node(best, start, end, cost + word, source, entry, right));
    }

    private int Connect(int right, int left) => _costs[right + _rightSize * left];

    private sealed record Node(Node? Previous, int Start, int End, long Cost, WordFile? Source, int Entry, int Right);

    private sealed class WordFile : IDisposable
    {
        private const int HeaderSize = 72;
        private const uint Magic = 0xef718f77;
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _start;
        private readonly int _arraySize;
        private readonly byte* _tokens;
        private readonly byte* _features;

        public WordFile(string path)
        {
            long length = new FileInfo(path).Length;
            _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* start = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            uint* header = (uint*)start;
            if (length < HeaderSize || (header[0] ^ Magic) != (uint)length
                || HeaderSize + (long)header[6] + header[7] + header[8] > length)
            {
                Dispose();
                throw new InvalidDataException($"{Path.GetFileName(path)} is not a dictionary of MeCab, or is damaged.");
            }

            _start = start + HeaderSize;
            _arraySize = (int)header[6] / 8;
            _tokens = _start + header[6];
            _features = _tokens + header[7];
        }

        public void Dispose()
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _file.Dispose();
        }

        // A token: left and right context, part of speech, cost, and where its text is.
        public (ushort Left, ushort Right, short Cost) GetCosts(int entry)
        {
            ushort* token = (ushort*)(_tokens + entry * 16L);
            return (token[0], token[1], (short)token[3]);
        }

        public string GetFeature(int entry)
        {
            byte* text = _features + *(uint*)(_tokens + entry * 16L + 8);
            return Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text));
        }

        public (int First, int Count) Find(ReadOnlySpan<byte> word)
        {
            foreach ((int length, int first, int count) in FindPrefixes(word))
            {
                if (length == word.Length)
                    return (first, count);
            }

            return default;
        }

        public List<(int Length, int First, int Count)> FindPrefixes(ReadOnlySpan<byte> text)
        {
            var found = new List<(int, int, int)>();
            uint at = (uint)Base(0);
            for (int i = 0; i <= text.Length; i++)
            {
                if (at < _arraySize && Check(at) == at && Base(at) is < 0 and int value)
                    found.Add((i, (int)((uint)(-value - 1) >> 8), (-value - 1) & 0xff));
                if (i == text.Length)
                    break;
                uint next = at + text[i] + 1;
                if (next >= _arraySize || Check(next) != at)
                    break;
                at = (uint)Base(next);
            }

            return found;
        }

        private int Base(uint unit) => ((int*)_start)[unit * 2];

        private uint Check(uint unit) => ((uint*)_start)[unit * 2 + 1];
    }
}
