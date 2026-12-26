using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// A platform preset that an earlier version made is named after a frame size and rates ("YouTube 4K 60fps"), so applying
// one sets them. Every other preset, such as one saved from an output, leaves them to the scene and the project.
[TestFixture]
public sealed class OutputPresetTests
{
    private static readonly PixelSize s_sceneSize = new(1920, 1080);

    [Test]
    public void Default_ffmpeg_video_settings_leave_level_unset()
    {
        var settings = new FFmpegVideoEncoderSettings();

        Assert.That(settings.Options.Value.Select(option => option.Name.Value), Does.Not.Contain("level"));
    }

    [Test]
    public void A_file_with_former_built_in_presets_is_kept_as_it_is_and_they_are_told_apart()
    {
        string file = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"output-presets-{Guid.NewGuid():N}.json");
        try
        {
            string[] formerNames = ["High Quality", "Medium Quality", "Low Quality", "HDR10 (PQ)", "HLG"];
            JsonObject preset = CreatePreset(s_sceneSize, new Rational(30, 1), keyframeRate: 60, 48000);
            JsonNode Entry(string name, string? presetKey = null) => OutputPresetItem.ToJson(new OutputPresetItem(
                SceneOutputExtension.Instance, (JsonObject)preset.DeepClone(), name, presetKey));
            new JsonArray(
            [
                .. formerNames.Select(name => Entry(name)),
                Entry("YouTube 4K 60fps", "Platform.YouTube_4K60"),
                // The name of a platform preset without its key is one of the user's.
                Entry("YouTube 1080p 60fps"),
                Entry("Mine"),
            ]).JsonSave(file);
            byte[] written = File.ReadAllBytes(file);

            var service = new OutputPresetService(file);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(file), Is.EqualTo(written), "A load writes nothing.");
                Assert.That(service.Items.Where(OutputPresetService.IsBuiltIn).Select(item => item.Name.Value),
                    Is.EqualTo(formerNames.Append("YouTube 4K 60fps")));
                Assert.That(service.Items.Where(item => !OutputPresetService.IsBuiltIn(item)).Select(item => item.Name.Value),
                    Is.EqualTo(new[] { "YouTube 1080p 60fps", "Mine" }));
            });

            service.SaveItems();
            Assert.That(File.ReadAllBytes(file), Is.EqualTo(written));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [AvaloniaTest]
    public async Task A_platform_preset_applies_the_frame_size_and_rates_it_is_named_after()
    {
        EditViewModel editor = await OpenEditor();
        using var output = CreateOutput(editor);
        JsonObject preset = CreatePreset(new PixelSize(3840, 2160), new Rational(60, 1), keyframeRate: 120, 48000);
        preset[OutputViewModel.AppliesFrameSizeAndRatesKey] = true;

        output.Apply(preset);

        EncodingController controller = output.Controller.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoSettings.SourceSize.Value, Is.EqualTo(s_sceneSize));
            Assert.That(controller.VideoSettings.DestinationSize.Value, Is.EqualTo(new PixelSize(3840, 2160)));
            Assert.That(controller.VideoSettings.FrameRate.Value, Is.EqualTo(new Rational(60, 1)));
            Assert.That(controller.VideoSettings.KeyframeRate.Value, Is.EqualTo(120));
            Assert.That(controller.AudioSettings.SampleRate.Value, Is.EqualTo(48000));
        });
    }

    [AvaloniaTest]
    public async Task A_preset_saved_from_an_output_keeps_the_frame_size_and_rates()
    {
        EditViewModel editor = await OpenEditor();
        JsonObject preset;
        using (OutputViewModel saved = CreateOutput(editor))
        {
            EncodingController source = saved.Controller.Value!;
            source.VideoSettings.DestinationSize.Value = new PixelSize(3840, 2160);
            source.VideoSettings.FrameRate.Value = new Rational(60, 1);
            source.VideoSettings.Bitrate.Value = 45_000_000;
            source.AudioSettings.SampleRate.Value = 48000;
            preset = saved.ToPreset();
        }

        using var output = CreateOutput(editor);
        output.Apply(preset);

        EncodingController controller = output.Controller.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoSettings.DestinationSize.Value, Is.EqualTo(s_sceneSize));
            Assert.That(controller.VideoSettings.FrameRate.Value, Is.EqualTo(new Rational(30, 1)));
            Assert.That(controller.AudioSettings.SampleRate.Value, Is.EqualTo(44100));
            Assert.That(controller.VideoSettings.Bitrate.Value, Is.EqualTo(45_000_000), "the rest of the preset still applies");
        });
    }

    // Renaming the output file keeps the encoder, so the settings move to a new controller. The output size moves
    // with them, like the rates, whether the user typed it or a preset set it.
    [AvaloniaTest]
    public async Task Changing_only_the_destination_keeps_the_output_size_and_rates()
    {
        EditViewModel editor = await OpenEditor();
        using var output = CreateOutput(editor);
        EncodingController original = output.Controller.Value!;
        original.VideoSettings.DestinationSize.Value = new PixelSize(1280, 720);
        original.VideoSettings.FrameRate.Value = new Rational(24000, 1001);
        original.AudioSettings.SampleRate.Value = 96000;
        original.AudioSettings.Channels.Value = 7;
        original.AudioSettings.Bitrate.Value = 192_000;

        output.DestinationFile.Value = Path.Combine(Path.GetDirectoryName(original.OutputFile)!, "renamed.mp4");

        EncodingController renamed = output.Controller.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.Not.SameAs(original));
            Assert.That(renamed.VideoSettings.DestinationSize.Value, Is.EqualTo(new PixelSize(1280, 720)));
            Assert.That(renamed.VideoSettings.FrameRate.Value, Is.EqualTo(new Rational(24000, 1001)));
            Assert.That(renamed.AudioSettings.SampleRate.Value, Is.EqualTo(96000));
            Assert.That(renamed.AudioSettings.Channels.Value, Is.EqualTo(7));
            Assert.That(renamed.AudioSettings.Bitrate.Value, Is.EqualTo(192_000));
            Assert.That(renamed.VideoSettings.SourceSize.Value, Is.EqualTo(s_sceneSize));
        });
    }

    // Only settings carried over to a new file keep their output size. A new output, or another encoder, starts at
    // the scene's size even when the encoder gives its settings an output size of its own.
    [AvaloniaTest]
    public async Task A_new_controller_starts_at_the_scene_size_whatever_the_encoder_default()
    {
        EditViewModel editor = await OpenEditor();
        var sized = new TestEncoder(defaultSize: new PixelSize(640, 360));
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "new.mp4");
        output.SelectedEncoder.Value = sized;
        PixelSize created = output.Controller.Value!.VideoSettings.DestinationSize.Value;

        output.SelectedEncoder.Value = new TestEncoder();
        output.Controller.Value!.VideoSettings.DestinationSize.Value = new PixelSize(1280, 720);
        output.SelectedEncoder.Value = sized;

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.EqualTo(s_sceneSize), "a new output");
            Assert.That(output.Controller.Value!.VideoSettings.DestinationSize.Value, Is.EqualTo(s_sceneSize),
                "another encoder");
        });
    }

    private static async Task<EditViewModel> OpenEditor()
        => (await TestShell.OpenNewSceneAsync("output-presets", s_sceneSize.Width, s_sceneSize.Height)).Editor;

    private static OutputViewModel CreateOutput(EditViewModel editor)
    {
        var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(
            Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "presets.mp4");
        output.SelectedEncoder.Value = new TestEncoder();
        return output;
    }

    private static JsonObject CreatePreset(PixelSize size, Rational frameRate, int keyframeRate, int sampleRate)
    {
        var video = new VideoEncoderSettings
        {
            SourceSize = { Value = size },
            DestinationSize = { Value = size },
            FrameRate = { Value = frameRate },
            KeyframeRate = { Value = keyframeRate },
            Bitrate = { Value = 45_000_000 }
        };
        var audio = new AudioEncoderSettings { SampleRate = { Value = sampleRate } };
        return new JsonObject
        {
            ["VideoSettings"] = EncoderSettingsJson.Serialize(video),
            ["AudioSettings"] = EncoderSettingsJson.Serialize(audio)
        };
    }
}
