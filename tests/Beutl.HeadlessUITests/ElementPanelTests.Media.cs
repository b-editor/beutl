using System.Collections.Concurrent;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.IO;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Engine.Audio;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// The fields of files that can be seen or heard.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_picture_is_shown_with_its_size_and_one_that_is_gone_says_so()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string path = Path.Combine(folder.FullName, "picture.png");
            using (var bitmap = new SKBitmap(40, 20))
            using (SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100))
                File.WriteAllBytes(path, data.ToArray());

            using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage { Source = { Value = Read<ImageSource>(path) } });
            IProperty<ImageSource?> source = ((SourceImage)panel.Object).Source;
            var field = (StorageFileEditor)panel.Field(source);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Details is not null);
            Assert.Multiple(() =>
            {
                Assert.That(DetailsOf(field), Is.EqualTo("40 × 20"));
                Assert.That((field.Preview as Avalonia.Controls.Image)?.Source, Is.Not.Null);
            });

            source.Value = Read<ImageSource>(Path.Combine(folder.FullName, "gone.png"));
            HeadlessTestHelpers.Render(3);
            Assert.That(DetailsOf(field), Is.EqualTo(MessageStrings.FileDoesNotExist));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_drawing_is_shown_and_a_picture_that_cannot_be_read_leaves_the_plain_field()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            // A name that would be another one as an address.
            string drawing = Path.Combine(folder.FullName, "50%20off.svg");
            File.WriteAllText(drawing, "<svg xmlns='http://www.w3.org/2000/svg' width='40' height='20'><rect width='40' height='20' fill='red'/></svg>");
            string broken = Path.Combine(folder.FullName, "broken.png");
            File.WriteAllText(broken, "This is no picture.");

            using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage { Source = { Value = Read<ImageSource>(drawing) } });
            IProperty<ImageSource?> source = ((SourceImage)panel.Object).Source;
            var field = (StorageFileEditor)panel.Field(source);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Details is not null);
            Assert.Multiple(() =>
            {
                Assert.That(DetailsOf(field), Is.EqualTo("40 × 20"));
                Assert.That((field.Preview as Avalonia.Controls.Image)?.Source, Is.Not.Null);
            });

            source.Value = Read<ImageSource>(broken);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Preview is null);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Several_elements_with_different_files_have_no_picture()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string[] paths = [Path.Combine(folder.FullName, "a.png"), Path.Combine(folder.FullName, "b.png")];
            using (var bitmap = new SKBitmap(40, 20))
            using (SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            {
                foreach (string path in paths)
                    File.WriteAllBytes(path, data.ToArray());
            }

            using Panel_ panel = await Panel_.OpenAsync(
                () => new SourceImage { Source = { Value = Read<ImageSource>(paths[0]) } },
                () => new SourceImage { Source = { Value = Read<ImageSource>(paths[1]) } });
            var field = (StorageFileEditor)panel.Field(((SourceImage)panel.Object).Source);
            Assert.That((field.Preview, PropertyFieldPanel.GetMixedText(field)), Is.EqualTo(((object?)null, Strings.PropertyPanel_Mixed)));

            ((SourceImage)panel.Elements[1].Objects[0]).Source.Value = Read<ImageSource>(paths[0]);
            panel.Tab.MultipleElements.Value!.Refresh();
            await HeadlessTestHelpers.WaitUntilAsync(() => ((StorageFileEditor)panel.Field(((SourceImage)panel.Object).Source)).Preview is not null);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // Each of several elements can play it at another speed or from another start.
    [AvaloniaTest]
    [TestCase(1, true)]
    [TestCase(2, false)]
    public async Task A_sound_has_a_waveform_while_one_element_plays_it(int count, bool hasWaveform)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        var decoder = new LateDecoder();
        try
        {
            string path = Path.Combine(folder.FullName, "sound" + LateDecoder.Extension);
            WriteWave(path, seconds: 1);
            TestShell.Decoders.Register(decoder);
            using Panel_ panel = await Panel_.OpenAsync(
                [.. Enumerable.Repeat<Func<EngineObject>>(() => new SourceSound { Source = { Value = Read<SoundSource>(path) } }, count)]);
            var field = (StorageFileEditor)panel.Field(((SourceSound)panel.Object).Source);
            await panel.RestAsync();
            Assert.That(field.Preview, hasWaveform ? Is.Not.Null : Is.Null);
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task The_waveform_of_a_sound_follows_the_model_that_isolates_its_voices()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        var decoder = new LateDecoder();
        var voices = new TestVoiceIsolation { IsInstalled = false };
        try
        {
            string path = Path.Combine(folder.FullName, "sound" + LateDecoder.Extension);
            WriteWave(path, seconds: 1, level: 0.4);
            TestShell.Decoders.Register(decoder);
            TestShell.Decoders.VoiceIsolation = voices;
            using Panel_ panel = await Panel_.OpenAsync(() =>
            {
                var sound = new SourceSound { Source = { Value = Read<SoundSource>(path) } };
                ((AudioEffectGroup)sound.Effect.Value!).Children.Add(new NoiseReductionEffect { Keep = { Value = NoiseReductionKeep.VoiceOnly } });
                return sound;
            });
            var field = (StorageFileEditor)panel.Field(((SourceSound)panel.Object).Source);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Details is not null && Peak() > 0.3);

            // As when the download ends while the element is selected.
            voices.IsInstalled = true;
            TestShell.Decoders.Invalidate();
            await HeadlessTestHelpers.WaitUntilAsync(() => Peak() < 0.2);

            float Peak() => ((Control)field.Preview!).GetVisualDescendants().OfType<WaveformControl>().Single().TryGetChunk(10, out WaveformChunk chunk)
                ? chunk.MaxValue
                : 0.25f;
        }
        finally
        {
            TestShell.Decoders.VoiceIsolation = null;
            TestShell.Decoders.Unregister(decoder);
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_sound_says_how_much_of_it_its_element_uses()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        var decoder = new LateDecoder();
        try
        {
            string path = Path.Combine(folder.FullName, "sound" + LateDecoder.Extension);
            WriteWave(path, seconds: 4);
            // The element is two seconds long.
            using Panel_ panel = await Panel_.OpenAsync(() => new SourceSound { Source = { Value = Read<SoundSource>(path) } });
            var sound = (SourceSound)panel.Object;
            var field = (StorageFileEditor)panel.Field(sound.Source);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Preview is null);

            // As when FFmpeg is installed while the element is selected.
            TestShell.Decoders.Register(decoder);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Details is not null);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("2")));

            sound.OffsetPosition.Value = MediaTime.FromSeconds(3);
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("1")), "Of the last second there is nothing more to use.");
            sound.OffsetPosition.Value = MediaTime.FromSeconds(-1);
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("1")), "The first second is before the file.");
            sound.OffsetPosition.Value = MediaTime.Zero;

            sound.Speed.Value = 50;
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("1")));

            sound.Effect.Value = new AudioEffectGroup { Children = { new TimeStretchEffect() } };
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Seconds("4")), "The effect plays more or less of the file.");
            sound.Effect.Value.IsEnabled.Value = false;
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("1")));

            Animate(sound.Speed, (0, 50), (1, 100));
            HeadlessTestHelpers.Render(2);
            Assert.That(DetailsOf(field), Is.EqualTo(Seconds("4")), "What a speed that moves uses is not known.");
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
            folder.Delete(recursive: true);
        }

        static string Seconds(string seconds) => string.Format(Strings.PropertyPanel_Seconds, seconds);

        static string Used(string seconds) => string.Format(Strings.PropertyPanel_UsedLength, Seconds("4"), Seconds(seconds));
    }

    [AvaloniaTest]
    public void What_is_used_of_a_file_is_left_out_while_more_than_its_own_speed_decides_it()
    {
        // Two of the four seconds, but the last one lies behind the end.
        var video = new SourceVideo { OffsetPosition = { Value = MediaTime.FromSeconds(3) } };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.AddObject(video);
        string whole = string.Format(Strings.PropertyPanel_Seconds, "4");
        Assert.That(Describe(), Is.EqualTo(Used("1")));
        video.IsLoop.Value = true;
        Assert.That(Describe(), Is.EqualTo(Used("2")));

        Animate(video.IsLoop, (0, true), (1, false));
        Assert.That(Describe(), Is.EqualTo(whole));
        ((IAnimatablePropertyAdapter)PropertyAdapters.PropertyAdapterFactory.CreateAdapter(video.IsLoop, video)).Animation = null;
        Assert.That(Describe(), Is.EqualTo(Used("2")));

        element.AddObject(new DrawableTimeController());
        Assert.That(Describe(), Is.EqualTo(whole));

        string Describe() => MediaFieldPreview.Describe(MediaTime.FromSeconds(4), element, video);

        string Used(string seconds) => string.Format(Strings.PropertyPanel_UsedLength, whole, string.Format(Strings.PropertyPanel_Seconds, seconds));
    }

    // The file of a sound can be that of a video, whose size the file browser shows.
    [AvaloniaTest]
    public async Task A_file_has_other_details_as_a_sound_than_as_a_video()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string path = Path.Combine(folder.FullName, "both" + LateDecoder.Extension);
            WriteWave(path, seconds: 1);
            var decoder = new LateDecoder();
            var decoders = new DecoderRegistry(new());
            decoders.Register(decoder);
            using var files = new FileThumbnailService(decoders, TestShell.Templates);
            foreach (MediaFileKind kind in new[] { MediaFileKind.Audio, MediaFileKind.Video, MediaFileKind.Audio })
                await files.GetMediaInfoAsync(path, kind, CancellationToken.None);
            Assert.That(decoder.Asked, Is.EqualTo(new[] { MediaMode.Audio, MediaMode.Video, MediaMode.Audio }));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static string? DetailsOf(StorageFileEditor field)
        => field.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "Details") is { IsEffectivelyVisible: true } details
            ? details.Text
            : null;

    // Reads sounds of a type that nothing else in the tests reads, as FFmpeg does once it is installed.
    private sealed class LateDecoder : IDecoderInfo
    {
        public const string Extension = ".mp3";

        // The streams it was asked for.
        public ConcurrentQueue<MediaMode> Asked { get; } = [];

        public string Name => "Late";

        public MediaReader? Open(string file, MediaOptions options)
        {
            Asked.Enqueue(options.StreamsToLoad);
            return BuiltInDecoders.Wave.Open(file, options);
        }

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [Extension];
    }

    // The same level throughout, in 8000 samples a second of 16 bits each.
    private static void WriteWave(string path, int seconds, double level = 0)
    {
        const int rate = 8000;
        int length = rate * seconds * sizeof(short);
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length);
        for (int i = 0; i < rate * seconds; i++)
            writer.Write((short)(level * short.MaxValue));
    }
}
