using Beutl.Speech;

namespace Beutl.UnitTests.Speech;

[TestFixture]
public class SpeechTests
{
    [TestCase("0", "零")]
    [TestCase("10", "十")]
    [TestCase("2026", "二千二十六")]
    [TestCase("100010000", "一億一万")]
    // A number that starts with a zero is read digit by digit.
    [TestCase("090", "〇九〇")]
    public void Numbers_AreReadAsTheDictionaryWritesThem(string digits, string kanji)
        => Assert.That(JapaneseTranscriber.ToKanji(digits), Is.EqualTo(kanji));

    [TestCase("キャット", "ky a cl t o")]
    [TestCase("ティー", "t i i")]
    [TestCase("フュ", "fy u")]
    [TestCase("しんぶん", "sh i N b u N")]
    public void Kana_BecomesTheSoundsOfTheModel(string kana, string sounds)
        => Assert.That(string.Join(' ', JapanesePhonemes.FromKana(kana).Select(static id => JapanesePhonemes.Names[id])), Is.EqualTo(sounds));

    [Test]
    public void Resampling_KeepsWhatTheModelsHear_AndLeavesOutWhatWouldFoldIntoIt()
    {
        float[] heard = SpeechResampler.Resample(CreateTone(1000, 48000, 0.5), 48000);
        float[] tooHigh = SpeechResampler.Resample(CreateTone(12000, 48000, 0.5), 48000);

        float[] expected = CreateTone(1000, SpeechFeatures.SampleRate, 0.5);
        Assert.That(heard, Has.Length.EqualTo(expected.Length));
        // The ends have nothing on their other side.
        Assert.That(heard[100..^100], Is.EqualTo(expected[100..^100]).Within(0.01f));
        Assert.That(tooHigh[100..^100].Max(MathF.Abs), Is.LessThan(0.01f));
    }

    [Test]
    public void Features_TellLowFromHigh_InEveryTenMilliseconds()
    {
        float[] features = SpeechFeatures.Compute(
            [.. CreateTone(400, SpeechFeatures.SampleRate, 0.5), .. CreateTone(3000, SpeechFeatures.SampleRate, 0.5)], out int frames);

        Assert.That(frames, Is.EqualTo(100));
        float[] first = [.. Enumerable.Range(0, SpeechFeatures.Bands).Select(band => features.AsSpan(band * frames + 5, 40).ToArray().Average())];
        int low = Array.IndexOf(first, first.Max());
        int high = Array.IndexOf(first, first.Min());
        Assert.That(low, Is.LessThan(high), "the band of the first tone is below that of the second one");
        // Each band is measured against itself.
        Assert.That(features.AsSpan(low * frames, frames).ToArray().Average(), Is.Zero.Within(0.001));
    }

    private static float[] CreateTone(double frequency, int rate, double seconds)
        => [.. Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)Math.Sin(2 * Math.PI * frequency * i / rate) * 0.5f)];

    [Test]
    public void Path_FindsWhereEachSoundIs_AlsoTheSameOneTwice()
    {
        // No sound, 1, 1, no sound, 1, 2, and no sound again.
        int[] heard = [0, 1, 1, 0, 1, 2, 0];
        float[] scores = [.. heard.SelectMany(static best => Enumerable.Range(0, 3).Select(sound => sound == best ? -0.1f : -5f))];

        Assert.That(PhonemeAligner.FindPath(scores, heard.Length, 3, [1, 1, 2]), Is.EqualTo(new[] { (1, 2), (4, 4), (5, 5) }));
        Assert.That(PhonemeAligner.FindPath(scores.AsSpan(0, 9), 3, 3, [1, 1, 2]), Is.Null, "three steps are too few for a repeated sound");
    }

    [Test]
    public void Transcript_KnowsWhatIsMissing_AndReplacesWhatIsHeardAgain()
    {
        Transcript transcript = Transcript.Empty
            .With(new SpeechRange(0, 5), [new("一", 1, 2), new("二", 3, 4)])
            .With(new SpeechRange(10, 15), [new("三", 11, 12)]);

        Assert.That(transcript.FindMissing(new SpeechRange(2, 20)), Is.EqualTo(new[] { new SpeechRange(5, 10), new SpeechRange(15, 20) }));

        transcript = transcript.With(new SpeechRange(2.5, 10), [new("弐", 3, 4)]);

        Assert.That(transcript.Words.Select(static word => word.Text), Is.EqualTo(new[] { "一", "弐", "三" }));
        Assert.That(transcript.Ranges, Is.EqualTo(new[] { new SpeechRange(0, 15) }));
    }

    [Test]
    public void Correction_CanBeUndone_AfterMoreWasWrittenDown()
    {
        SpeechWord[] words = [new("今日", 0, 1), new("と", 1, 2), new("はれ", 2, 3)];
        SpeechWord[] corrected = [new("京都", 0, 2)];
        Transcript transcript = Transcript.Empty.With(new SpeechRange(0, 3), words).Replace(words[..2], corrected);
        Assert.That(transcript.Words, Is.EqualTo(new[] { corrected[0], words[2] }));

        SpeechWord later = new("です", 4, 5);
        transcript = transcript.With(new SpeechRange(3, 6), [later]).Replace(corrected, words[..2]);

        Assert.That(transcript.Words, Is.EqualTo(words.Append(later)));
        Assert.That(transcript.Replace(corrected, []), Is.SameAs(transcript), "words that are not there any more");
    }

    [Test]
    public void Cuts_AreJoined_AndGoWhereWordsComeBack()
    {
        Transcript transcript = Transcript.Empty.WithCut(new SpeechRange(1, 2)).WithCut(new SpeechRange(5, 6)).WithCut(new SpeechRange(2, 4));
        Assert.That(transcript.Cuts, Is.EqualTo(new[] { new SpeechRange(1, 4), new SpeechRange(5, 6) }));

        Assert.That(transcript.WithoutCut(new SpeechRange(2, 5.5)).Cuts, Is.EqualTo(new[] { new SpeechRange(1, 2), new SpeechRange(5.5, 6) }));
    }

    // A project that somebody else made can have links in it.
    [Test]
    [Platform(Exclude = "Win", Reason = "Links need a privilege there.")]
    public void File_ThatIsALink_IsNeitherReadNorWrittenThrough()
    {
        string project = Directory.CreateTempSubdirectory("beutl_transcript_").FullName;
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(project, ".beutl", "transcripts")).FullName;
            string other = Path.Combine(project, "other.txt");
            const string Other = """{"ranges": [], "words": []}""";
            File.WriteAllText(other, Other);
            File.CreateSymbolicLink(Path.Combine(folder, "key.json"), other);
            Assert.That(TranscriptFiles.Read(project, "key"), Is.Null);

            TranscriptFiles.Write(project, "key", Transcript.Empty.With(new SpeechRange(0, 1), []));

            Assert.That(File.ReadAllText(other), Is.EqualTo(Other));
            Assert.That(TranscriptFiles.Read(project, "key")?.Ranges, Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(1));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Test]
    public void File_IsReadAsItWasWritten_AndADamagedOneIsNone()
    {
        string project = Directory.CreateTempSubdirectory("beutl_transcript_").FullName;
        try
        {
            Transcript transcript = Transcript.Empty.With(new SpeechRange(0, 3.5), [new("えーと、", 0, 0.5, IsFiller: true), new("晴れ", 1, 2)])
                .WithCut(new SpeechRange(0, 1));
            var subtitle = new SpeechSubtitle(Guid.NewGuid(), [Guid.NewGuid()], 1, 2, "晴れ", 1.2, 5, "template");
            transcript = transcript with { Subtitles = [subtitle] };
            TranscriptFiles.Write(project, "key", transcript);

            Transcript read = TranscriptFiles.Read(project, "key")!;
            Assert.That(read.Words, Is.EqualTo(transcript.Words));
            Assert.That(read.Ranges, Is.EqualTo(transcript.Ranges));
            Assert.That(read.Cuts, Is.EqualTo(transcript.Cuts));
            Assert.That(read.Subtitles.Single() with { Elements = subtitle.Elements }, Is.EqualTo(subtitle));
            Assert.That(read.Subtitles.Single().Elements, Is.EqualTo(subtitle.Elements));

            string file = Directory.GetFiles(Path.Combine(project, ".beutl", "transcripts")).Single();
            foreach (string damaged in new[]
                     {
                         """{"words": [""", """{"words": []}""",
                         """{"ranges": [], "words": [{"text": null, "start": 0, "end": 1}]}""",
                         """{"ranges": [], "words": [{"text": "a", "start": 2, "end": 3}, {"text": "b", "start": 1, "end": 2}]}""",
                         """{"ranges": [{"start": 0, "end": 1e100}], "words": []}""",
                     })
            {
                File.WriteAllText(file, damaged);
                Assert.That(TranscriptFiles.Read(project, "key"), Is.Null, damaged);
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }
}
