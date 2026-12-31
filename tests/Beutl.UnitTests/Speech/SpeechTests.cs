using System.Text;
using Beutl.Editor;
using Beutl.RuntimeComponents;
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
    public void Path_CanTakeEveryRowTwice_ForFastSpeech()
        => Assert.That(PhonemeAligner.FindPath([-5, -0.1f, -5, -5, -5, -0.1f], 4, 3, [1, 2], blank: 0, stepsPerRow: 2), Is.EqualTo(new[] { (0, 1), (2, 3) }));

    [Test]
    public void Edges_GoToWhereAWordLikelyStartsAndEnds_InTheOrderOfTheWords()
    {
        // The words start at 12 and 40 and end at 30 and 58, a little away from where they were found roughly.
        var boundaries = new float[100 * 2];
        Array.Fill(boundaries, -8);
        (boundaries[12 * 2], boundaries[30 * 2 + 1], boundaries[40 * 2], boundaries[58 * 2 + 1]) = (8, 8, 8, 8);

        Assert.That(WordAligner.PlaceEdges(boundaries, 100, [(16, 32), (32, 64)]), Is.EqualTo(new[] { (12, 30), (40, 58) }));
        Assert.That(WordAligner.PlaceEdges(boundaries, 4, [(0, 2), (2, 4)]), Is.Null, "too little room for two words");
    }

    [Test]
    public void Pieces_BecomeWords_WithThePunctuationAndTheSpaceAfterThem()
    {
        Assert.That(MultilingualTranscriber.Divide([" ...", " Uh", ",", " every", "one", " costs", " $", "5", "."]), Is.EqualTo(new[] { "Uh, ", "everyone ", "costs ", "$5. " }));
        Assert.That(MultilingualTranscriber.Divide([" Ça", " va", " ?"]), Is.EqualTo(new[] { "Ça ", "va ? " }));
        Assert.That(MultilingualTranscriber.Divide([" 羽毛", "会", "飞", "。", "Ma", "la", " B"]), Is.EqualTo(new[] { "羽毛", "会", "飞。", "Mala ", "B " }));
    }

    [TestCase("Uh, ", "en", true)]
    [TestCase("um ", "en", true)]
    [TestCase("Umbrella ", "en", false)]
    // The same letters are the word "one" in Portuguese, and "at" in German.
    [TestCase("um ", "pt", false)]
    [TestCase("um ", "de", false)]
    [TestCase("Ähm, ", "de", true)]
    public void Fillers_AreThoseOfTheLanguage(string word, string language, bool isFiller)
        => Assert.That(MultilingualTranscriber.IsFiller(word, language), Is.EqualTo(isFiller));

    [TestCase("Straße, ", "▁strasse")]
    [TestCase("3.5% ", "▁3.5")]
    [TestCase("l’été ", "▁lété")]
    public void Letters_AreThoseThatTheModelTimes(string word, string letters)
        => Assert.That(WordAligner.Prepare(word), Is.EqualTo(letters));

    [Test]
    public void Tokens_AreJoinedInTheOrderOfTheFile_AndUnknownLettersAreBytes()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                {"model": {"vocab": {"a": 0, "b": 1, "c": 2, "bc": 3, "ab": 4, "<0xC3>": 5, "<0xA9>": 6}, "merges": [["b", "c"], ["a", "b"]]}}
                """);
            var tokens = new BpeTokenizer(file);

            Assert.That(tokens.Encode("abcabé"), Is.EqualTo(new[] { 0, 3, 4, 5, 6 }));
            Assert.That(tokens.GetToken(3), Is.EqualTo("bc"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void Loop_IsWrittenOnce()
    {
        List<int> tokens = [7, .. Enumerable.Repeat(new[] { 1, 2 }, 8).SelectMany(static turn => turn)];
        Assert.That(CohereModel.EndLoop(tokens), Is.True);
        Assert.That(tokens, Is.EqualTo(new[] { 7, 1, 2 }));

        Assert.That(CohereModel.EndLoop([1, 2, 1, 2, 1, 2, 3]), Is.False);
    }

    [Test]
    public void Graph_HasItsProductsInWholeNumbers_AndTheRestAsItWas()
    {
        // A model with a version and a graph of two nodes, of which the second one is such a product.
        byte[] other = [0x22, 3, .. "Add"u8];
        byte[] product = [0x22, 11, .. "MatMulNBits"u8];
        byte[] level = [0x2a, 21, 0x0a, 14, .. "accuracy_level"u8, 0x18, 4, 0xa0, 0x01, 2];
        byte[] Create(byte[] last)
        {
            byte[] graph = [0x0a, (byte)other.Length, .. other, 0x0a, (byte)last.Length, .. last];
            return [0x08, 10, 0x3a, (byte)graph.Length, .. graph];
        }

        Assert.That(OnnxGraphFile.WithIntegerProducts(Create(product)), Is.EqualTo(Create([.. product, .. level])));
        Assert.That(() => OnnxGraphFile.WithIntegerProducts([0x3a, 100, 1]), Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void Sound_IsDividedWhereItIsQuiet_WithoutAShortRest()
    {
        const int Second = SpeechFeatures.SampleRate;
        float[] sound = CreateTone(400, Second, 45);
        Array.Clear(sound, 21 * Second, Second / 2);
        Array.Clear(sound, 33 * Second, Second / 2);

        Assert.That(Find(sound.Length), Is.EqualTo(21.25).Within(0.3), "the rest would be too short after 33 seconds");
        Assert.That(Find(90 * Second), Is.EqualTo(33.25).Within(0.3));

        double Find(int rest) => SpeechTranscriber.FindPieceLength(sound, 35 * Second, rest) / (double)Second;
    }

    [Test]
    public void Sentences_EndWithTheirPunctuation_InEveryScript()
    {
        Assert.That(new[] { "home. ", "晴れです。", "Really?” ", "كيف؟ " }.All(SpeechText.EndsSentence), Is.True);
        Assert.That(new[] { "Dr. ", "J. ", "well... ", "3.5 " }.Any(SpeechText.EndsSentence), Is.False);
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
            string folder = Directory.CreateDirectory(Path.Combine(project, "transcripts")).FullName;
            string other = Path.Combine(project, "other.txt");
            const string Other = """{"ranges": [], "words": []}""";
            File.WriteAllText(other, Other);
            File.CreateSymbolicLink(Path.Combine(folder, "key.transcript.json"), other);
            Assert.That(TranscriptFiles.Read(project, "key")?.Transcript, Is.Null);

            TranscriptFiles.Write(project, "key", Transcript.Empty.With(new SpeechRange(0, 1), []));

            Assert.That(File.ReadAllText(other), Is.EqualTo(Other));
            Assert.That(TranscriptFiles.Read(project, "key")?.Transcript?.Ranges, Has.Length.EqualTo(1));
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

            Transcript read = TranscriptFiles.Read(project, "key")!.Value.Transcript!;
            Assert.That(read.Words, Is.EqualTo(transcript.Words));
            Assert.That(read.Ranges, Is.EqualTo(transcript.Ranges));
            Assert.That(read.Cuts, Is.EqualTo(transcript.Cuts));
            Assert.That(read.Subtitles.Single() with { Elements = subtitle.Elements }, Is.EqualTo(subtitle));
            Assert.That(read.Subtitles.Single().Elements, Is.EqualTo(subtitle.Elements));

            string file = Directory.GetFiles(Path.Combine(project, "transcripts")).Single();
            Assert.That(File.ReadAllLines(file), Has.One.Contains("晴れ").And.Contains("\"start\":1,\"end\":2}"), "each word has a line, which the history can show");
            foreach (string damaged in new[]
                     {
                         """{"words": [""", """{"words": []}""",
                         """{"ranges": [], "words": [{"text": null, "start": 0, "end": 1}]}""",
                         """{"ranges": [], "words": [{"text": "a", "start": 2, "end": 3}, {"text": "b", "start": 1, "end": 2}]}""",
                         """{"ranges": [{"start": 0, "end": 1e100}], "words": []}""",
                     })
            {
                File.WriteAllText(file, damaged);
                Assert.That(TranscriptFiles.Read(project, "key")?.Transcript, Is.Null, damaged);
            }
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    // The version history puts back an earlier file, and another computer can send one.
    [Test]
    public async Task File_ThatSomebodyElseWrites_IsReadAgain_AndALaterVersionStays()
    {
        string project = Directory.CreateTempSubdirectory("beutl_transcript_").FullName;
        try
        {
            string media = Path.Combine(project, "talk.wav");
            File.WriteAllText(media, "speech");
            using var components = new RuntimeComponentManager(project, static () => throw new InvalidOperationException());
            using TranscriptionService service = TranscriptionService.Create(components, static () => throw new InvalidOperationException(), project);
            service.Update(project, media, static known => known.With(new SpeechRange(0, 3), [new("suny", 1, 2)]));
            (_, string file) = ProjectTranscriptFiles.Find(project).Single();
            string first = File.ReadAllText(file);
            service.Update(project, media, static known => known.Replace(known.Words, [new("sunny", 1, 2)]));

            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Changed += _ => changed.TrySetResult();
            File.WriteAllText(file, first);
            // Looks at the file meanwhile, so the test does not write it before that is over: the look would read a part of it.
            Assert.That(service.TryFind(project, media, out Transcript? known), Is.True);
            Assert.That(known!.Words.Single().Text, Is.EqualTo("sunny"));
            await changed.Task.WaitAsync(TestLimits.Hang);
            Assert.That(service.Find(project, media)!.Words.Single().Text, Is.EqualTo("suny"));

            // While another program has it open, such as a backup.
            string other = Encoding.UTF8.GetString(Encoding.UTF8.Preamble) + first;
            File.WriteAllText(file, other);
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                service.Update(project, media, static known => known.With(new SpeechRange(0, 3), [new("snow", 1, 2)]));
            Assert.That(File.ReadAllBytes(file), Is.EqualTo(Encoding.UTF8.GetBytes(other)));
            Assert.That(service.Find(project, media)!.Words.Single().Text, Is.EqualTo("suny"));

            string later = first.Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal);
            File.WriteAllText(file, later);
            service.Update(project, media, static known => known.With(new SpeechRange(0, 3), [new("rain", 1, 2)]));
            Assert.That(service.Find(project, media)!.Words.Single().Text, Is.EqualTo("rain"));
            Assert.That(File.ReadAllText(file), Is.EqualTo(later));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }
}
