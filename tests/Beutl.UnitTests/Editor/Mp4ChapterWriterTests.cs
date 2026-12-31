using System.Buffers.Binary;
using System.Text;
using Beutl.Models;

namespace Beutl.UnitTests.Editor;

// With files that have the boxes which matter, and a few bytes in place of a picture. What players make of the chapters was tried with
// files of FFmpeg and AVFoundation.
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class Mp4ChapterWriterTests : IDisposable
{
    private const string Media = "the picture and the sound";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"beutl-chapters-{Guid.NewGuid():N}.mp4");

    public void Dispose() => File.Delete(_file);

    [Test]
    public void The_tracks_get_chapters_and_still_find_their_samples([Values] bool isMovieFirst)
    {
        byte[] type = Box("ftyp", "isom\0\0\0\0"u8.ToArray()), media = Box("mdat", Encoding.ASCII.GetBytes(Media));
        int movie = Movie(0).Length;
        File.WriteAllBytes(_file, isMovieFirst
            ? [.. type, .. Movie(type.Length + movie + 8), .. media]
            : [.. type, .. media, .. Movie(type.Length + 8)]);

        Assert.That(Mp4ChapterWriter.TryWrite(_file, [new(2, "豆を挽く"), new(5.5, "A & B"), new(60, "After the end")], "Scene"), Is.True);
        AssertChapters(("Scene", 2), ("豆を挽く", 3.5), ("A & B", 4.5));

        // Once more, as when an export is made again from what is there.
        Assert.That(Mp4ChapterWriter.TryWrite(_file, [new(0, "Only one")], "Scene"), Is.True);
        AssertChapters(("Only one", 10));
        Assert.That(File.ReadAllBytes(_file).AsSpan().IndexOf("moov"u8) < File.ReadAllBytes(_file).AsSpan().IndexOf("mdat"u8), Is.EqualTo(isMovieFirst));
    }

    [Test]
    public void A_place_that_would_not_fit_any_more_stays_and_the_movie_goes_to_the_end()
    {
        const uint Last = uint.MaxValue - 10;
        byte[] type = Box("ftyp", "isom\0\0\0\0"u8.ToArray());
        File.WriteAllBytes(_file, [.. type, .. Movie(Last), .. Box("mdat", Encoding.ASCII.GetBytes(Media))]);

        Assert.That(Mp4ChapterWriter.TryWrite(_file, [new(0, "One")], ""), Is.True);
        byte[] bytes = File.ReadAllBytes(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Boxes(bytes).Select(box => box.Type), Is.EqualTo(new[] { "ftyp", "free", "mdat", "mdat", "moov" }));
            Assert.That(ReadPlace(Tracks(bytes)[0]), Is.EqualTo(Last));
        }
    }

    [Test]
    public void A_file_of_another_kind_stays_as_it_is([Values("no boxes", "in fragments", "longer than it is")] string kind)
    {
        byte[] bytes = kind switch
        {
            "no boxes" => Encoding.ASCII.GetBytes("RIFF and so on, which is no box at all"),
            "in fragments" => Box("moov", [.. Header(), .. Track(0), .. Box("mvex", [])]),
            _ => [0, 0, 1, 0, .. "moov"u8],
        };
        File.WriteAllBytes(_file, bytes);

        Assert.That(Mp4ChapterWriter.TryWrite(_file, [new(0, "One")], ""), Is.False);
        Assert.That(File.ReadAllBytes(_file), Is.EqualTo(bytes));
    }

    [Test]
    public void A_file_stays_as_it_is_when_the_disk_is_full([Values] bool isMovieFirst)
    {
        byte[] type = Box("ftyp", "isom\0\0\0\0"u8.ToArray()), media = Box("mdat", Encoding.ASCII.GetBytes(Media));
        int movie = Movie(0).Length;
        byte[] bytes = isMovieFirst ? [.. type, .. Movie(type.Length + movie + 8), .. media] : [.. type, .. media, .. Movie(type.Length + 8)];
        using var file = new FullDisk(bytes, room: 10);

        Assert.That(Mp4ChapterWriter.TryWrite(file, [new(0, "One")], ""), Is.False);
        Assert.That(file.ToArray(), Is.EqualTo(bytes));
    }

    [Test]
    public void The_list_for_a_description_has_hours_only_when_there_are_any()
    {
        Assert.That(ExportChapter.ToList([new(0, "a"), new(65.9, "b")]), Is.EqualTo("00:00 a\n01:05 b"));
        Assert.That(ExportChapter.ToList([new(0, "a"), new(3725, "b")]), Is.EqualTo("0:00:00 a\n1:02:05 b"));
    }

    // Takes as much as there is room for, and fails with the rest.
    private sealed class FullDisk : MemoryStream
    {
        private readonly long _end;

        public FullDisk(byte[] bytes, int room)
        {
            _end = bytes.Length + room;
            Write(bytes);
        }

        // A stream that is derived from this one gets the spans here too.
        public override void Write(byte[] buffer, int offset, int count)
        {
            int taken = (int)Math.Clamp(_end - Position, 0, count);
            base.Write(buffer, offset, taken);
            if (taken < count) throw new IOException("The disk is full.");
        }
    }

    // What a player reads: the texts of the track that the first one names, for as long as each lasts, and the list in the user data.
    private void AssertChapters(params (string Name, double Seconds)[] expected)
    {
        byte[] bytes = File.ReadAllBytes(_file);
        byte[][] tracks = Tracks(bytes);
        long place = ReadPlace(tracks[0]);
        Assert.That(Encoding.ASCII.GetString(bytes, (int)place, Media.Length), Is.EqualTo(Media), "the samples");

        uint id = ReadInt(Find(tracks[0], "tref", "chap"), 0);
        byte[] texts = tracks.Single(track => ReadInt(Find(track, "tkhd"), 12) == id);
        double scale = ReadInt(Find(texts, "mdia", "mdhd"), 12);
        byte[] table = Find(texts, "mdia", "minf", "stbl"), times = Find(table, "stts"), sizes = Find(table, "stsz");
        int at = (int)BinaryPrimitives.ReadInt64BigEndian(Find(table, "co64").AsSpan(8));
        var read = new List<(string, double)>();
        for (int i = 0; i < ReadInt(times, 4); i++)
        {
            read.Add((Encoding.UTF8.GetString(bytes, at + 2, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at))), ReadInt(times, 12 + (i * 8)) / scale));
            at += (int)ReadInt(sizes, 12 + (i * 4));
        }

        Assert.That(read, Is.EqualTo(expected));
        byte[] list = Find(Find(bytes, "moov"), "udta", "chpl");
        Assert.That(Encoding.UTF8.GetString(list), Does.EndWith(expected[^1].Name), "the list in the user data");
    }

    private static byte[] Movie(uint place) => Box("moov", [.. Header(), .. Track(place)]);

    private static byte[] Movie(int place) => Movie((uint)place);

    // 10 seconds in units of 1/1000, and 2 as the next ID of a track.
    private static byte[] Header() => Box("mvhd", [.. Ints(0, 0, 0, 1000, 10_000), .. new byte[76], .. Ints(2)]);

    private static byte[] Track(uint place) => Box("trak",
    [
        .. Box("tkhd", Ints(1, 0, 0, 1, 0, 10_000)),
        .. Box("mdia", [.. Box("hdlr", [.. new byte[8], .. "vide"u8]), .. Box("minf", Box("stbl", Box("stco", Ints(0, 1, place))))]),
    ]);

    private static byte[] Box(string type, byte[] body) => [.. Ints((uint)body.Length + 8), .. Encoding.ASCII.GetBytes(type), .. body];

    private static byte[] Ints(params uint[] numbers) => [.. numbers.SelectMany(number => BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(number)))];

    private static uint ReadInt(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));

    private static long ReadPlace(byte[] track) => ReadInt(Find(track, "mdia", "minf", "stbl", "stco"), 8);

    private static byte[][] Tracks(byte[] file) => [.. Boxes(Find(file, "moov")).Where(box => box.Type == "trak").Select(box => box.Body)];

    private static byte[] Find(byte[] bytes, params string[] path)
        => path.Aggregate(bytes, (inside, type) => Boxes(inside).First(box => box.Type == type).Body);

    private static List<(string Type, byte[] Body)> Boxes(byte[] bytes)
    {
        var boxes = new List<(string, byte[])>();
        for (int at = 0; at < bytes.Length; at += (int)ReadInt(bytes, at))
            boxes.Add((Encoding.ASCII.GetString(bytes, at + 4, 4), bytes[(at + 8)..(at + (int)ReadInt(bytes, at))]));
        return boxes;
    }
}
