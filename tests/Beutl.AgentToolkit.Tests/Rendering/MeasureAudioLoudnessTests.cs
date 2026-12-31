using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class MeasureAudioLoudnessTests
{
    private const int SampleRate = 48000;

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
        _decoders.Register(new WaveDecoderInfo());
    }

    [Test]
    public async Task Scene_mix_follows_the_master_volume()
    {
        Scene scene = CreateScene((-14, 4));
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        MeasureAudioLoudnessResponse full = Read(await tools.MeasureAudioLoudness());
        scene.MasterVolume.Value = 50;
        MeasureAudioLoudnessResponse half = Read(await tools.MeasureAudioLoudness());

        Assert.Multiple(() =>
        {
            Assert.That((full.Target, full.SampleRate, full.Channels), Is.EqualTo(("scene", SampleRate, 2)));
            Assert.That(full.AnalyzedWindow, Is.EqualTo(new AudioLoudnessWindow(0, 4)));
            Assert.That(full.Overall.IntegratedLufs, Is.EqualTo(-14).Within(0.1));
            Assert.That(full.Overall.TruePeakDbtp, Is.EqualTo(-14).Within(0.1));
            Assert.That(full.Sections, Is.Null);
            Assert.That(half.Overall.IntegratedLufs, Is.EqualTo(-20.02).Within(0.1));
        });
    }

    // The scene's time range starts after zero, and every reported time counts from there.
    [Test]
    public async Task Scene_mix_is_measured_by_section_marker_and_element()
    {
        Scene scene = CreateScene((-12, 2), (-28, 2));
        scene.Start.Value = MediaTime.FromSeconds(1);
        scene.Duration.Value = MediaTime.FromSeconds(3);
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "quiet"));
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "loud"));
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        MeasureAudioLoudnessResponse bySection = Read(await tools.MeasureAudioLoudness(
            sections: [new AudioLoudnessSectionInput("loud", 0, 1), new AudioLoudnessSectionInput("quiet", 1, 3)]));
        MeasureAudioLoudnessResponse byMarker = Read(await tools.MeasureAudioLoudness(perMarker: true));
        MeasureAudioLoudnessResponse byElement = Read(await tools.MeasureAudioLoudness(layer: 1));
        MeasureAudioLoudnessResponse otherLayer = Read(await tools.MeasureAudioLoudness(layer: 5));

        Assert.Multiple(() =>
        {
            AssertSections(bySection, null, null);
            AssertSections(byMarker, scene.Markers[1].Id.Value.ToString(), scene.Markers[0].Id.Value.ToString());
            AssertSections(byElement, scene.Children[0].Id.Value.ToString(), scene.Children[1].Id.Value.ToString());
            Assert.That(otherLayer.Sections, Is.Empty);
        });

        static void AssertSections(MeasureAudioLoudnessResponse response, string? loudId, string? quietId)
        {
            Assert.That(
                response.Sections!.Select(section => (section.Name, section.Id, section.StartSeconds, section.EndSeconds)),
                Is.EqualTo(new[] { ("loud", loudId, 0d, 1d), ("quiet", quietId, 1d, 3d) }));
            Assert.That(
                response.Sections!.Select(section => section.Readings.IntegratedLufs),
                Is.EqualTo(new double?[] { -12, -28 }).Within(0.1));
        }
    }

    [Test]
    public async Task Scene_with_a_missing_source_is_not_measured_as_silence()
    {
        Scene scene = CreateScene((-14, 1));
        File.Delete(Path.Combine(_directory, "0.wav"));
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        ToolResult<MeasureAudioLoudnessResponse> result = await tools.MeasureAudioLoudness();

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
    }

    [Test]
    public async Task Invalid_arguments_are_rejected_by_name()
    {
        Scene scene = CreateScene((-14, 1));
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);
        string path = Path.Combine(_directory, "0.wav");

        await AssertRejected(tools.MeasureAudioLoudness(startSeconds: -1), "startSeconds");
        await AssertRejected(tools.MeasureAudioLoudness(durationSeconds: 0), "durationSeconds");
        await AssertRejected(tools.MeasureAudioLoudness(sampleRate: 0), "sampleRate");
        await AssertRejected(tools.MeasureAudioLoudness(silenceThresholdDb: 1), "silenceThresholdDb");
        await AssertRejected(tools.MeasureAudioLoudness(silenceMinDurationSeconds: 0), "silenceMinDurationSeconds");
        await AssertRejected(tools.MeasureAudioLoudness(perMarker: true, layer: 0), "sections");
        await AssertRejected(tools.MeasureAudioLoudness(sections: [new AudioLoudnessSectionInput("x", 2, 1)]), "sections");
        await AssertRejected(tools.MeasureAudioLoudness(path, perMarker: true), "perMarker");
        await AssertRejected(tools.MeasureAudioLoudness(path, layer: 0), "layer");

        static async Task AssertRejected(ValueTask<ToolResult<MeasureAudioLoudnessResponse>> call, string target)
        {
            ToolError? error = (await call).Error;
            Assert.That((error?.Code, error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, target)));
        }
    }

    [Test]
    public async Task Headless_server_measures_a_file_without_a_session()
    {
        string path = Path.Combine(_directory, "file.wav");
        WriteSine(path, -16, 2);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            Path.Combine(_directory, "profile"));

        JsonElement value = await CallAsync(path);
        JsonElement missing = await CallAsync(Path.Combine(_directory, "missing.wav"));

        Assert.Multiple(() =>
        {
            Assert.That(value.GetProperty("value").GetProperty("target").GetString(), Is.EqualTo("file"));
            Assert.That(
                value.GetProperty("value").GetProperty("overall").GetProperty("integratedLufs").GetDouble(),
                Is.EqualTo(-16).Within(0.1));
            Assert.That(missing.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo(ErrorCode.MediaNotFound));
        });

        async Task<JsonElement> CallAsync(string file)
        {
            CallToolResult result = await server.Client.CallToolAsync(
                "measure_audio_loudness", new Dictionary<string, object?> { ["path"] = file });
            return JsonSerializer.Deserialize<JsonElement>(result.Content.OfType<TextContentBlock>().Single().Text);
        }
    }

    [Test]
    public async Task Export_reports_the_levels_of_the_written_file()
    {
        // An encoder that halves the level, so the mix's own levels would be wrong.
        ExportVideoResponse response = await ExportAsync(async (controller, _, samples, _) =>
        {
            using var writer = new WaveFileWriter(
                controller.OutputFile, WaveFormat.CreateIeeeFloatWaveFormat((int)samples.SampleRate, 2));
            for (long written = 0; written < samples.SampleCount; written += SampleRate)
            {
                using AudioBuffer? block = await samples.ReadNextSamples(SampleRate);
                for (int i = 0; i < block!.SampleCount; i++)
                {
                    writer.WriteSample(block.GetChannelData(0)[i] / 2);
                    writer.WriteSample(block.GetChannelData(1)[i] / 2);
                }
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(response.AudioIntegratedLufs, Is.EqualTo(-21.02).Within(0.1));
            Assert.That(response.AudioTruePeakDbtp, Is.EqualTo(-21.02).Within(0.1));
            Assert.That(response.Warnings, Is.Empty);
        });
    }

    // The scene is a sine at -15 LUFS, whose peak is as high as its loudness.
    [TestCase(-20, null, -20, false)]
    [TestCase(-6, null, -6, false)]
    [TestCase(-6, -9, -9, true)]
    public async Task Export_brings_the_sound_to_the_loudness_that_was_asked_for(
        double target, double? peakLimit, double expected, bool isShort)
    {
        ExportVideoResponse response = await ExportAsync(async (controller, _, samples, _) =>
        {
            using AudioBuffer? sound = await samples.ReadNextSamples((int)samples.SampleCount);
            using var writer = new WaveFileWriter(controller.OutputFile, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
            for (int i = 0; i < sound!.SampleCount; i++)
            {
                writer.WriteSample(sound.GetChannelData(0)[i]);
                writer.WriteSample(sound.GetChannelData(1)[i]);
            }
        }, target, peakLimit);

        Assert.Multiple(() =>
        {
            Assert.That(response.AudioIntegratedLufs, Is.EqualTo(expected).Within(0.3));
            Assert.That(response.AudioTruePeakDbtp, Is.LessThanOrEqualTo((peakLimit ?? -1) + 0.1));
            Assert.That(response.Warnings, isShort ? Has.One.Contains("cannot be brought to -6 LUFS") : Is.Empty);
        });
    }

    [Test]
    public async Task Export_succeeds_when_its_audio_cannot_be_read_back()
    {
        ExportVideoResponse response = await ExportAsync(
            (controller, _, _, token) => File.WriteAllTextAsync(controller.OutputFile, "not audio", token));

        Assert.Multiple(() =>
        {
            Assert.That(response.AudioIntegratedLufs, Is.Null);
            Assert.That(response.AudioTruePeakDbtp, Is.Null);
            Assert.That(response.Warnings, Has.One.Contains("could not be measured"));
        });
    }

    private async Task<ExportVideoResponse> ExportAsync(
        Func<Extensibility.EncodingController, Extensibility.IFrameProvider, Extensibility.ISampleProvider, CancellationToken, Task> encode,
        double? loudnessLufs = null,
        double? peakLimitDbtp = null)
    {
        using var session = new AgentToolkitTestSession(CreateScene((-15, 2)));
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(
            session.CreateManager(),
            new EncoderRegistration(new DelegateEncoder(".wav", encode, videoEnabled: false)),
            jobs,
            decoders: _decoders);

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(Path.Combine(_directory, "out.wav"), sampleRate: SampleRate, loudnessLufs: loudnessLufs, peakLimitDbtp: peakLimitDbtp);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!.Result!;
    }

    private static MeasureAudioLoudnessResponse Read(ToolResult<MeasureAudioLoudnessResponse> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    // One element after another on layer 1, each with a sine; a level in dBFS is also its loudness in LUFS.
    private Scene CreateScene(params (double Level, double Seconds)[] clips)
    {
        var scene = new Scene(64, 64, "mix")
        {
            Uri = new Uri(Path.Combine(_directory, "mix.scene")),
            SampleRate = { Value = SampleRate },
        };
        MediaTime start = MediaTime.Zero;
        for (int i = 0; i < clips.Length; i++)
        {
            string path = Path.Combine(_directory, $"{i}.wav");
            WriteSine(path, clips[i].Level, clips[i].Seconds);
            var source = new SoundSource();
            source.ReadFrom(new Uri(path));
            var element = new Element
            {
                Name = { Value = i == 0 ? "loud" : "quiet" },
                Start = { Value = start },
                Length = { Value = MediaTime.FromSeconds(clips[i].Seconds) },
                ZIndex = { Value = 1 },
            };
            element.AddObject(new SourceSound { Source = { Value = source } });
            scene.Children.Add(element);
            start += element.Length.Value;
        }

        scene.Duration.Value = start;
        return scene;
    }

    private static void WriteSine(string path, double level, double seconds)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        for (int i = 0; i < seconds * SampleRate; i++)
        {
            float sample = (float)(Math.Pow(10, level / 20) * Math.Sin(2 * Math.PI * 1000 * i / SampleRate));
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }
}
