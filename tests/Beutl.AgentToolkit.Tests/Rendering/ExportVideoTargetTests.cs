using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;

namespace Beutl.AgentToolkit.Tests.Rendering;

// What makes the file: the encoder, its own settings, and the presets of the export panel.
[TestFixture]
public sealed class ExportVideoTargetTests
{
    private string _directory = null!;

    private string PresetFile => Path.Combine(_directory, "output-presets.json");

    [SetUp]
    public void SetUp() => _directory = TestWorkspace.CreateDirectory();

    [Test]
    public async Task A_named_encoder_exports_with_settings_of_its_own()
    {
        var first = new ToneEncoder();
        var second = new SecondEncoder();
        using var host = new Host(CreateScene(), PresetFile, first, second);

        ExportVideoResponse exported = Value(await host.Tools.ExportVideo(
            host.Output, encoder: "secondencoder",
            videoSettings: new JsonObject { ["look"] = "warm", ["Bitrate"] = 1234, ["Quality"] = 0.3 }, audioSettings: new JsonObject { ["Bitrate"] = 64000 }));
        (ToneController? unused, ToneController used) = (first.Last, second.Last!);
        ToolResult<ExportOptionsResponse> options = await host.Tools.ListExportOptions("tone");

        Assert.Multiple(() =>
        {
            Assert.That(unused, Is.Null);
            Assert.That(exported.Encoder, Is.EqualTo(nameof(SecondEncoder)));
            Assert.That(used.VideoSettings.Look.Value, Is.EqualTo(ToneLook.Warm));
            Assert.That(used.VideoSettings.Bitrate.Value, Is.EqualTo(1234));
            Assert.That(used.VideoSettings.Quality.Value, Is.EqualTo(0.3f));
            Assert.That(used.VideoSettings.KeyframeRate.Value, Is.EqualTo(12), "what is not named stays");
            Assert.That(used.AudioSettings.Bitrate.Value, Is.EqualTo(64000));
            Assert.That(options.Value!.Encoders.Select(encoder => encoder.Name), Is.EqualTo(new[] { nameof(ToneEncoder), nameof(SecondEncoder) }));
            EncoderSetting look = options.Value.Encoders[0].VideoSettings!.Single(setting => setting.Name == "Look");
            Assert.That(look.Value!.GetValue<string>(), Is.EqualTo("Cold"));
            Assert.That(look.Choices, Is.EqualTo(new[] { "Cold", "Warm" }));
            Assert.That(options.Value.Encoders[0].VideoSettings!.Select(setting => setting.Name), Does.Not.Contain("FrameRate"));
        });
    }

    [Test]
    public async Task A_preset_gives_what_the_call_leaves_open()
    {
        var scene = CreateScene();
        new ProfileExportPresets(PresetFile).Save(CreatePreset("Vertical"));
        var encoder = new ToneEncoder();
        using var host = new Host(scene, PresetFile, new SecondEncoder(), encoder);

        ExportVideoResponse exported = Value(await host.Tools.ExportVideo(host.Output, preset: "Vertical"));
        ToneController used = encoder.Last!;
        ExportVideoResponse changed = Value(await host.Tools.ExportVideo(
            host.Output + "2.tone", preset: "vertical", width: 32, height: 32, frameRateNumerator: 10, bitrate: 99));

        Assert.Multiple(() =>
        {
            Assert.That(exported.Encoder, Is.EqualTo(nameof(ToneEncoder)), "the encoder of the preset, and not the first one");
            Assert.That((exported.Width, exported.Height), Is.EqualTo(((int?)18, (int?)32)));
            Assert.That(exported.Frames, Is.EqualTo(25), "the frame rate of the preset");
            Assert.That(used.VideoSettings.Look.Value, Is.EqualTo(ToneLook.Warm));
            Assert.That(used.VideoSettings.Bitrate.Value, Is.EqualTo(7_000));
            Assert.That(used.VideoSettings.SourceSize.Value, Is.EqualTo(new PixelSize(18, 32)), "it fills the frame, as the preset says");
            Assert.That((changed.Width, changed.Height, changed.Frames), Is.EqualTo(((int?)32, (int?)32, 10L)));
            Assert.That(encoder.Last!.VideoSettings.Bitrate.Value, Is.EqualTo(99));
            Assert.That(encoder.Last.VideoSettings.Look.Value, Is.EqualTo(ToneLook.Warm));
        });
    }

    [Test]
    public async Task The_settings_of_an_export_are_saved_as_a_preset_and_deleted_again()
    {
        // A preset of an earlier version, which nobody is offered, and one that is no preset for scenes stay in the file.
        new JsonArray(
            new JsonObject { ["Extension"] = ExportPresetFormat.SceneOutput, ["Json"] = new JsonObject(), ["Name"] = "High Quality" },
            new JsonObject { ["Extension"] = "[Other].Extension", ["Json"] = new JsonObject(), ["Name"] = "Mine" }).JsonSave(PresetFile);
        using var host = new Host(CreateScene(), PresetFile, new ToneEncoder());

        ExportVideoResponse exported = Value(await host.Tools.ExportVideo(
            host.Output, videoSettings: new JsonObject { ["Look"] = "Warm" }, width: 18, height: 32, frameFit: "crop", sampleRate: 22050, savePresetAs: " Mine "));
        ExportPresetOption saved = (await host.Tools.ListExportOptions()).Value!.Presets.Single();
        ExportPreset preset = host.Presets.List().Single();
        ToolResult<DeleteExportPresetResponse> deleted = host.Tools.DeleteExportPreset("Mine");

        Assert.Multiple(() =>
        {
            Assert.That(exported.SavedPreset, Is.EqualTo("Mine"));
            Assert.That((saved.Name, saved.FileType, saved.Encoder), Is.EqualTo(("Mine", ".tone", nameof(ToneEncoder))));
            Assert.That((saved.Width, saved.Height, saved.SampleRate), Is.EqualTo(((int?)18, (int?)32, (int?)22050)));
            Assert.That(preset.FrameFit, Is.EqualTo(FrameFitMode.Crop));
            Assert.That(preset.Loudness, Is.Null);
            Assert.That(preset.Settings["VideoSettings"]!["Look"], Is.Not.Null);
            Assert.That(deleted.IsSuccess, Is.True, deleted.Error?.Message);
            Assert.That(host.Presets.List(), Is.Empty);
            Assert.That(JsonNode.Parse(File.ReadAllText(PresetFile))!.AsArray().Select(entry => entry!["Name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "High Quality", "Mine" }));
        });
    }

    [Test]
    public async Task What_is_not_there_is_refused_before_anything_is_written()
    {
        new ProfileExportPresets(PresetFile).Save(new ExportPreset("Gone", new JsonObject { ["SelectedEncoder"] = "[Gone].Extension:Encoder" }));
        using var host = new Host(CreateScene(), PresetFile, new ToneEncoder());

        (string Target, ToolResult<ExportVideoResult> Result)[] refused =
        [
            ("encoder", await host.Tools.ExportVideo(host.Output, encoder: "Nobody")),
            ("outputPath", await host.Tools.ExportVideo(Path.ChangeExtension(host.Output, ".other"), encoder: nameof(ToneEncoder))),
            ("preset", await host.Tools.ExportVideo(host.Output, preset: "Nobody")),
            ("preset", await host.Tools.ExportVideo(host.Output, preset: "Gone")),
            ("videoSettings", await host.Tools.ExportVideo(host.Output, videoSettings: new JsonObject { ["Nothing"] = 1 })),
            ("videoSettings", await host.Tools.ExportVideo(host.Output, videoSettings: new JsonObject { ["FrameRate"] = "10" })),
            ("videoSettings", await host.Tools.ExportVideo(host.Output, videoSettings: new JsonObject { ["Look"] = "Blue" })),
            // The setting takes the nearest value in place of it.
            ("videoSettings", await host.Tools.ExportVideo(host.Output, videoSettings: new JsonObject { ["Quality"] = 2 })),
            ("audioSettings", await host.Tools.ExportVideo(host.Output, audioSettings: new JsonObject { ["Bitrate"] = "fast" })),
            ("encoder", await host.Tools.ExportVideo(host.Output, encoder: nameof(ToneEncoder), videoCodec: "libx264")),
            ("computer", await host.Tools.ExportVideo(host.Output, computer: "Studio PC")),
        ];

        Assert.Multiple(() =>
        {
            foreach ((string target, ToolResult<ExportVideoResult> result) in refused)
                Assert.That((result.Error?.Code, result.Error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, target)), result.Error?.Message);
            Assert.That(Directory.GetFiles(_directory, "*.tone"), Is.Empty);
        });
    }

    // An encoder of an extension can write several files, under names that the call does not have.
    [TestCase(false)]
    [TestCase(true)]
    public async Task No_file_is_replaced_without_consent_whatever_the_encoder_names_it(bool confirmed)
    {
        var encoder = new ToneEncoder { Parts = 2 };
        using var host = new Host(CreateScene(), PresetFile, encoder);
        string first = Path.Combine(_directory, "movie_0.tone"), second = Path.Combine(_directory, "movie_1.tone");
        File.WriteAllText(second, "earlier");

        ToolResult<ExportVideoResult> result = await host.Tools.ExportVideo(host.Output, confirmOverwrite: confirmed);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(second), Is.EqualTo(confirmed ? "encoded" : "earlier"));
            Assert.That(File.Exists(first), Is.EqualTo(confirmed), "all of the files or none");
            Assert.That(result.Error?.Code, Is.EqualTo(confirmed ? null : ErrorCode.OutputNotPublished));
            Assert.That(result.Error?.Target, Is.EqualTo(confirmed ? null : second));
            Assert.That((result.Value?.Result?.OutputPath, result.Value?.Result?.FileCount), Is.EqualTo(confirmed ? (first, (int?)2) : (null, null)));
        });
    }

    // A preset has the factors of the panel, and what it cannot keep is told.
    [TestCase(null, 2, 0)]
    [TestCase(1f, 1, 0)]
    [TestCase(3f, 1, 1)]
    public async Task The_supersampling_of_a_preset_can_be_changed(float? renderScale, int saved, int warnings)
    {
        new ProfileExportPresets(PresetFile).Save(new ExportPreset("Fine", new JsonObject
        {
            [ExportPresetFormat.Encoder] = TypeFormat.ToString(typeof(ToneEncoder)),
            [ExportPresetFormat.Supersampling] = 2,
        }));
        using var host = new Host(CreateScene(), PresetFile, new ToneEncoder());

        ExportVideoResponse exported = Value(await host.Tools.ExportVideo(host.Output, preset: "Fine", renderScale: renderScale, savePresetAs: "Used"));

        Assert.That(host.Presets.List().Single(preset => preset.Name == "Used").Supersampling, Is.EqualTo(saved));
        Assert.That(exported.Warnings.Count(warning => warning.Contains("does not keep renderScale")), Is.EqualTo(warnings));
    }

    // The panel names the encoder of the editor, which the installed server does not have.
    [Test]
    public void A_preset_for_FFmpeg_sets_up_the_encoder_that_needs_no_editor()
    {
        var video = new FFmpegVideoEncoderSettings { Codec = { Value = new CodecRecord("libx265", "libx265") }, Options = { Value = [new("crf", "31")] } };
        var preset = new ExportPreset("HEVC", new JsonObject
        {
            [ExportPresetFormat.Encoder] = ExportPresetFormat.FFmpegEncoder,
            [ExportPresetFormat.Video] = EncoderSettingsJson.Serialize(video),
            [ExportPresetFormat.Audio] = EncoderSettingsJson.Serialize(new FFmpegAudioEncoderSettings { Channels = { Value = 1 }, Bitrate = { Value = 96_000 } }),
        });
        var encoders = new EncoderRegistration(new ToneEncoder(), new FFmpegHeadlessEncodingExtension());

        var controller = (FFmpegEncodingControllerProxy)encoders.RequireOf(preset, "movie.mp4").CreateController("movie.mp4");
        VideoExporter.ConfigureController(
            controller, CreateScene(), new Rational(30), 48000, crf: null, bitrate: null, output: new ExportOutputOptions { Preset = preset });

        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoSettings.Codec.Value.Name, Is.EqualTo("libx265"));
            Assert.That(controller.VideoSettings.Options.Value.Select(option => (option.Name.Value, option.Value.Value)), Is.EqualTo(new[] { ("crf", "31") }));
            Assert.That(controller.VideoSettings.DestinationSize.Value, Is.EqualTo(new PixelSize(32, 32)), "the size stays that of the scene");
            Assert.That((controller.AudioSettings.Channels.Value, controller.AudioSettings.SampleRate.Value), Is.EqualTo((2, 48000)));
            Assert.That(controller.AudioSettings.Bitrate.Value, Is.EqualTo(192_000), "the bit rate is scaled to the channels");
        });
    }

    // The encoder of an extension that a profile has installed exports in the installed server too.
    [Test]
    public async Task The_encoder_of_an_installed_extension_is_used_without_an_editor()
    {
        TestExtensionPackages.Install(_directory, "Test.Notes", "NotesEncoder", """
            using System.Collections.Generic;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;
            using Beutl.Media.Encoding;

            [Export]
            public sealed class NotesEncoder : ControllableEncodingExtension
            {
                public override IEnumerable<string> SupportExtensions() => new[] { ".notes" };

                public override EncodingController CreateController(string file) => new Controller(file);

                private sealed class Controller : EncodingController
                {
                    public Controller(string file) : base(file) { }

                    public override bool IsAudioEnabled => false;

                    public override VideoEncoderSettings VideoSettings { get; } = new();

                    public override AudioEncoderSettings AudioSettings { get; } = new();

                    public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
                        => await File.WriteAllTextAsync(OutputFile, frames.FrameCount + " frames", token);
                }
            }
            """, typeof(VideoEncoderSettings).Assembly.Location);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_directory);
        string output = Path.Combine(_directory, "movie.notes");
        await server.Client.CallToolAsync("create_project", new Dictionary<string, object?>
        {
            ["path"] = Path.Combine(_directory, "project", "movie.bep"),
            ["width"] = 16,
            ["height"] = 16,
            ["frameRate"] = 10,
            ["duration"] = "2",
        });

        var result = await server.Client.CallToolAsync("export_video", new Dictionary<string, object?> { ["outputPath"] = output });

        Assert.That(File.Exists(output) ? File.ReadAllText(output) : result.Content.ToString(), Is.EqualTo("20 frames"));
    }

    private static ExportVideoResponse Value(ToolResult<ExportVideoResult> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!.Result!;
    }

    // As the export panel saves it, for a picture of its own size and rate.
    private static ExportPreset CreatePreset(string name)
    {
        var settings = new ToneVideoSettings
        {
            Look = { Value = ToneLook.Warm },
            Bitrate = { Value = 7_000 },
            DestinationSize = { Value = new PixelSize(18, 32) },
            FrameRate = { Value = new Rational(25) },
        };
        return new ExportPreset(name, new JsonObject
        {
            [ExportPresetFormat.Encoder] = TypeFormat.ToString(typeof(ToneEncoder)),
            [ExportPresetFormat.Video] = EncoderSettingsJson.Serialize(settings),
            [ExportPresetFormat.FrameFit] = "Crop",
            [ExportPresetFormat.AppliesFrameSizeAndRates] = true,
        });
    }

    private Scene CreateScene() => new(32, 32, "target")
    {
        Uri = new Uri(Path.Combine(_directory, "target.scene")),
        Duration = { Value = MediaTime.FromSeconds(1) },
    };

    private sealed class Host : IDisposable
    {
        private readonly AgentToolkitTestSession _session;
        private readonly RenderJobManager _jobs = new();

        public Host(Scene scene, string presetFile, params ControllableEncodingExtension[] encoders)
        {
            _session = new AgentToolkitTestSession(scene);
            Presets = new ProfileExportPresets(presetFile);
            Output = Path.Combine(Path.GetDirectoryName(presetFile)!, "movie.tone");
            Tools = TestRenderTools.Create(_session.CreateManager(), new EncoderRegistration(encoders), _jobs, presets: Presets);
        }

        public IExportPresets Presets { get; }

        public RenderTools Tools { get; }

        public string Output { get; }

        public void Dispose()
        {
            _jobs.Dispose();
            _session.Dispose();
        }
    }

    public enum ToneLook
    {
        Cold,
        Warm,
    }

    public sealed class ToneVideoSettings : VideoEncoderSettings
    {
        public ToneVideoSettings() => ScanProperties<ToneVideoSettings>();

        public IProperty<ToneLook> Look { get; } = Property.CreateValue(ToneLook.Cold);

        [System.ComponentModel.DataAnnotations.Range(0f, 1f)]
        public IProperty<float> Quality { get; } = Property.CreateValue(0.8f);
    }

    // Writes as many numbered files as parts says, or the one that was asked for.
    public sealed class ToneController(string file, int parts) : EncodingController(file)
    {
        public override IReadOnlyList<string> OutputFiles => parts == 0 ? base.OutputFiles
            : [.. Enumerable.Range(0, parts).Select(i => Path.Combine(
                Path.GetDirectoryName(OutputFile)!, $"{Path.GetFileNameWithoutExtension(OutputFile)}_{i}{Path.GetExtension(OutputFile)}"))];

        public override ToneVideoSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
            => new(Task.WhenAll(OutputFiles.Select(path => File.WriteAllTextAsync(path, "encoded", token))));
    }

    public class ToneEncoder : ControllableEncodingExtension
    {
        // That of the last export, and null before the first one.
        public ToneController? Last { get; private set; }

        public int Parts { get; init; }

        public override IEnumerable<string> SupportExtensions() => [".tone"];

        public override EncodingController CreateController(string file) => Last = new ToneController(file, Parts);
    }

    public sealed class SecondEncoder : ToneEncoder;
}
