using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Controls.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.IO;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.Testing.Headless;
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
    public async Task A_sound_says_how_much_of_it_its_element_uses()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        try
        {
            string path = Path.Combine(folder.FullName, "sound.wav");
            WriteWave(path, seconds: 4);
            // The element is two seconds long.
            using Panel_ panel = await Panel_.OpenAsync(() => new SourceSound { Source = { Value = Read<SoundSource>(path) } });
            var sound = (SourceSound)panel.Object;
            var field = (StorageFileEditor)panel.Field(sound.Source);
            await HeadlessTestHelpers.WaitUntilAsync(() => field.Details is not null);
            Assert.That(DetailsOf(field), Is.EqualTo(Used("2")));

            sound.Speed.Value = 50;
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

    private static string? DetailsOf(StorageFileEditor field)
        => field.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "Details") is { IsEffectivelyVisible: true } details
            ? details.Text
            : null;

    private static T Read<T>(string path)
        where T : IFileSource, new()
    {
        var source = new T();
        source.ReadFrom(new Uri(path));
        return source;
    }

    // Silence in 8000 samples a second, of 16 bits each.
    private static void WriteWave(string path, int seconds)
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
        writer.Write(new byte[length]);
    }
}
