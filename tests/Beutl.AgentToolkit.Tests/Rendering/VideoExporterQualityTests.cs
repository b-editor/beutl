using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Collections;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tests.Rendering;

public sealed class VideoExporterQualityTests
{
    [Test]
    public void RequiresFFmpegWorker_is_true_for_an_ffmpeg_only_container()
    {
        var exporter = new VideoExporter(
            new EncoderRegistration(new ServiceCollection().BuildServiceProvider()),
            new DecoderRegistry(new())
        );

        // .webm is served only by the FFmpeg encoder on every platform.
        Assert.That(exporter.RequiresFFmpegWorker("out.webm"), Is.True);
    }

    [Test]
    public void RequiresFFmpegWorker_is_false_for_an_unregistered_container()
    {
        var exporter = new VideoExporter(
            new EncoderRegistration(new ServiceCollection().BuildServiceProvider()),
            new DecoderRegistry(new())
        );

        Assert.That(exporter.RequiresFFmpegWorker("out.xyz"), Is.False);
    }

    [Test]
    public void RequiresFFmpegWorker_is_false_on_macos_for_avfoundation_containers()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("AVFoundation is only registered on macOS.");
        }

        var exporter = new VideoExporter(
            new EncoderRegistration(new ServiceCollection().BuildServiceProvider()),
            new DecoderRegistry(new())
        );

        Assert.Multiple(() =>
        {
            Assert.That(exporter.RequiresFFmpegWorker("out.mp4"), Is.False);
            Assert.That(exporter.RequiresFFmpegWorker("out.mov"), Is.False);
        });
    }

    [Test]
    public void Crf_overrides_the_crf_option()
    {
        var settings = new FFmpegVideoEncoderSettings();

        VideoExporter.ApplyQualitySettings(settings, crf: 28, bitrate: null);

        AdditionalOption crf = settings.Options.Value.Single(option => option.Name.Value == "crf");
        Assert.That(crf.Value.Value, Is.EqualTo("28"));
    }

    [Test]
    public void Bitrate_sets_bitrate_and_drops_crf_option()
    {
        var settings = new FFmpegVideoEncoderSettings();

        VideoExporter.ApplyQualitySettings(settings, crf: null, bitrate: 4_000_000);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Bitrate.Value, Is.EqualTo(4_000_000));
            Assert.That(settings.Options.Value.Any(option => option.Name.Value == "crf"), Is.False);
        });
    }

    [Test]
    public void No_quality_arguments_leave_defaults_unchanged()
    {
        var settings = new FFmpegVideoEncoderSettings();
        int defaultBitrate = settings.Bitrate.Value;

        VideoExporter.ApplyQualitySettings(settings, crf: null, bitrate: null);

        Assert.Multiple(() =>
        {
            Assert.That(settings.Bitrate.Value, Is.EqualTo(defaultBitrate));
            Assert.That(
                settings.Options.Value.Single(option => option.Name.Value == "crf").Value.Value,
                Is.EqualTo("22")
            );
        });
    }

    [TestCase(
        FFColorPrimaries.UNSPECIFIED,
        FFColorTransfer.UNSPECIFIED,
        FFColorSpace.UNSPECIFIED,
        FFColorRange.UNSPECIFIED
    )]
    [TestCase(FFColorPrimaries.BT2020, FFColorTransfer.SMPTE2084, FFColorSpace.BT2020_NCL, FFColorRange.MPEG)]
    public void Quality_settings_preserve_ffmpeg_color_selection(
        FFColorPrimaries primaries,
        FFColorTransfer transfer,
        FFColorSpace matrix,
        FFColorRange range
    )
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.ColorPrimaries.Value = primaries;
        settings.ColorTrc.Value = transfer;
        settings.ColorSpace.Value = matrix;
        settings.ColorRange.Value = range;

        VideoExporter.ApplyQualitySettings(settings, crf: 28, bitrate: null);

        Assert.Multiple(() =>
        {
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(primaries));
            Assert.That(settings.ColorTrc.Value, Is.EqualTo(transfer));
            Assert.That(settings.ColorSpace.Value, Is.EqualTo(matrix));
            Assert.That(settings.ColorRange.Value, Is.EqualTo(range));
        });
    }

    [Test]
    public void Quality_settings_leave_avfoundation_defaults_to_the_encoder()
    {
        var settings = new AVFVideoEncoderSettings();

        VideoExporter.ApplyQualitySettings(settings, crf: null, bitrate: 4_000_000);

        Assert.Multiple(() =>
        {
            Assert.That(settings.ColorPrimaries.Value, Is.EqualTo(AVFVideoEncoderSettings.ColorPrimariesType.Default));
            Assert.That(
                settings.ColorTransfer.Value,
                Is.EqualTo(AVFVideoEncoderSettings.ColorTransferCharacteristic.Default)
            );
            Assert.That(settings.YCbCrMatrix.Value, Is.EqualTo(AVFVideoEncoderSettings.YCbCrMatrixType.Default));
        });
    }

    [Test]
    public void Crf_on_avfoundation_returns_an_explicit_ignored_parameter_warning()
    {
        var settings = new AVFVideoEncoderSettings();

        IReadOnlyList<string> warnings = VideoExporter.ApplyQualitySettings(settings, crf: 28, bitrate: null);

        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("AVFoundation").And.Contain("crf").And.Contain("ignored"));
    }

    [Test]
    public void Avfoundation_bitrate_measurement_warns_below_half_the_request()
    {
        string outputPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.mp4");
        try
        {
            using (FileStream stream = File.Create(outputPath))
            {
                stream.SetLength(100_000);
            }

            string? warning = VideoExporter.CreateAvFoundationBitrateWarning(
                outputPath,
                MediaTime.FromSeconds(2),
                requestedBitrate: 4_000_000
            );

            Assert.That(
                warning,
                Does.Contain("AVFoundation")
                    .And.Contain("400000")
                    .And.Contain("4000000")
                    .And.Contain("below 50%")
                    .And.Contain("container-wide approximation")
                    .And.Contain("audio")
                    .And.Contain("muxing")
            );
        }
        finally
        {
            File.Delete(outputPath);
        }
    }

    [Test]
    public void Avfoundation_bitrate_measurement_subtracts_known_audio_rate()
    {
        string outputPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.mp4");
        try
        {
            using (FileStream stream = File.Create(outputPath))
            {
                // 525,000 bytes over two seconds is a 2.1 Mbit/s container rate.
                stream.SetLength(525_000);
            }

            string? warning = VideoExporter.CreateAvFoundationBitrateWarning(
                outputPath,
                MediaTime.FromSeconds(2),
                requestedBitrate: 4_000_000,
                configuredAudioBitrate: 400_000
            );

            Assert.That(
                warning,
                Does.Contain("estimated average video bitrate")
                    .And.Contain("1700000")
                    .And.Contain("400000")
                    .And.Contain("2100000")
                    .And.Contain("below 50%")
            );
        }
        finally
        {
            File.Delete(outputPath);
        }
    }

    [Test]
    public void Encoder_options_replace_defaults_and_remove_an_option_with_an_empty_value()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mp4", new FFmpegEncodingSettings());
        var scene = new Scene(320, 180, "settings");
        var settings = new ExportEncoderSettings
        {
            EncoderOptions = new Dictionary<string, string>
            {
                ["preset"] = "veryfast",
                ["CRF"] = "",
                ["g"] = "30",
            },
        };

        VideoExporter.ConfigureController(controller, scene, new Rational(30), 44100, null, null, settings);

        CoreList<AdditionalOption> options = controller.VideoSettings.Options.Value;
        Assert.Multiple(() =>
        {
            Assert.That(options.Single(o => o.Name.Value == "preset").Value.Value, Is.EqualTo("veryfast"));
            Assert.That(options.Any(o => o.Name.Value.Equals("crf", StringComparison.OrdinalIgnoreCase)), Is.False);
            Assert.That(options.Single(o => o.Name.Value == "g").Value.Value, Is.EqualTo("30"));
        });
    }

    // The defaults the agent did not name, such as crf for an encoder without it, must not fail a strict encode; the
    // options it named and the crf parameter must.
    [Test]
    public void Only_the_options_the_agent_named_are_checked_strictly()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mov", new FFmpegEncodingSettings());
        var scene = new Scene(320, 180, "settings");
        var settings = new ExportEncoderSettings
        {
            VideoCodec = "prores_ks",
            EncoderOptions = new Dictionary<string, string> { ["profile"] = "3", ["preset"] = "" },
        };

        VideoExporter.ConfigureController(controller, scene, new Rational(30), 48000, 20, null, settings);

        Assert.Multiple(() =>
        {
            Assert.That(controller.RejectUnknownOptions, Is.True);
            Assert.That(controller.ExplicitVideoOptions, Is.EquivalentTo(new[] { "profile", "crf" }));
        });
    }

    // An audio-only file, such as WAV or MP3, has no video stream: the worker names no video encoder, and the result
    // reports no video settings instead of the defaults it never wrote.
    [Test]
    public void An_export_without_video_reports_no_video_settings()
    {
        var controller = new FFmpegEncodingControllerProxy("out.wav", new FFmpegEncodingSettings());

        ExportedEncoderSettings settings = VideoExporter.CreateExportedEncoderSettings(controller);

        Assert.Multiple(() =>
        {
            Assert.That(settings.VideoCodec, Is.Null);
            Assert.That(settings.PixelFormat, Is.Null);
            Assert.That(
                (settings.ColorPrimaries, settings.ColorTransfer, settings.ColorMatrix, settings.ColorRange),
                Is.EqualTo(((string?)null, (string?)null, (string?)null, (string?)null))
            );
            Assert.That(settings.EncoderOptions, Is.Empty);
            Assert.That(settings.VideoBitrate, Is.Null);
        });
    }

    [Test]
    public void An_explicit_audio_codec_lets_the_worker_pick_the_sample_format()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mkv", new FFmpegEncodingSettings());
        var scene = new Scene(320, 180, "settings");

        VideoExporter.ConfigureController(
            controller,
            scene,
            new Rational(30),
            48000,
            null,
            null,
            new ExportEncoderSettings { AudioCodec = "libopus" }
        );

        Assert.That(controller.AudioSettings.Format.Value, Is.EqualTo(FFmpegAudioEncoderSettings.AudioFormat.Default));
    }

    [Test]
    public void Encoder_settings_reach_the_settings_and_proxy()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mp4", new FFmpegEncodingSettings());
        var scene = new Scene(320, 180, "settings");
        var settings = new ExportEncoderSettings
        {
            VideoCodec = "libx265",
            PixelFormat = "yuv420p10le",
            ColorPrimaries = FFColorPrimaries.BT2020,
            ColorTransfer = FFColorTransfer.SMPTE2084,
            ColorMatrix = FFColorSpace.BT2020_NCL,
            ColorRange = FFColorRange.MPEG,
            AudioCodec = "libopus",
            AudioBitrate = 192000,
            ContainerOptions = new Dictionary<string, string> { ["movflags"] = "+faststart" },
        };

        VideoExporter.ConfigureController(controller, scene, new Rational(30), 48000, null, null, settings);

        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoSettings.Codec.Value.Name, Is.EqualTo("libx265"));
            Assert.That(controller.VideoSettings.ColorPrimaries.Value, Is.EqualTo(FFColorPrimaries.BT2020));
            Assert.That(controller.VideoSettings.ColorTrc.Value, Is.EqualTo(FFColorTransfer.SMPTE2084));
            Assert.That(controller.VideoSettings.ColorSpace.Value, Is.EqualTo(FFColorSpace.BT2020_NCL));
            Assert.That(controller.VideoSettings.ColorRange.Value, Is.EqualTo(FFColorRange.MPEG));
            Assert.That(
                controller.VideoSettings.ContainerOptions.Value.Select(o => (o.Name.Value, o.Value.Value)),
                Is.EqualTo(new[] { ("movflags", "+faststart") })
            );
            Assert.That(controller.PixelFormatName, Is.EqualTo("yuv420p10le"));
            Assert.That(controller.RejectUnknownOptions, Is.True);
            Assert.That(controller.AudioSettings.Codec.Value.Name, Is.EqualTo("libopus"));
            Assert.That(controller.AudioSettings.Bitrate.Value, Is.EqualTo(192000));
        });
    }

    [TestCase("bt709", FFColorPrimaries.BT709)]
    [TestCase("BT_709", FFColorPrimaries.BT709)]
    [TestCase("bt2020", FFColorPrimaries.BT2020)]
    [TestCase("smpte428_1", FFColorPrimaries.SMPTE428)]
    public void Color_primaries_names_are_matched(string name, FFColorPrimaries expected)
    {
        Assert.That(ExportColorNames.TryParsePrimaries(name, out FFColorPrimaries actual), Is.True);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCase("bt709", FFColorTransfer.BT709)]
    [TestCase("smpte2084", FFColorTransfer.SMPTE2084)]
    [TestCase("arib-std-b67", FFColorTransfer.ARIB_STD_B67)]
    [TestCase("bt2020-10", FFColorTransfer.BT2020_10)]
    [TestCase("smpte428_1", FFColorTransfer.SMPTE428)]
    public void Color_transfer_names_are_matched(string name, FFColorTransfer expected)
    {
        Assert.That(ExportColorNames.TryParseTransfer(name, out FFColorTransfer actual), Is.True);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCase("bt2020nc", FFColorSpace.BT2020_NCL)]
    [TestCase("bt2020_ncl", FFColorSpace.BT2020_NCL)]
    [TestCase("bt2020c", FFColorSpace.BT2020_CL)]
    [TestCase("chroma-derived-nc", FFColorSpace.CHROMA_DERIVED_NCL)]
    public void Color_matrix_names_are_matched(string name, FFColorSpace expected)
    {
        Assert.That(ExportColorNames.TryParseSpace(name, out FFColorSpace actual), Is.True);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCase("tv", FFColorRange.MPEG)]
    [TestCase("limited", FFColorRange.MPEG)]
    [TestCase("mpeg", FFColorRange.MPEG)]
    [TestCase("pc", FFColorRange.JPEG)]
    [TestCase("full", FFColorRange.JPEG)]
    [TestCase("jpeg", FFColorRange.JPEG)]
    public void Color_range_aliases_are_matched(string name, FFColorRange expected)
    {
        Assert.That(ExportColorNames.TryParseRange(name, out FFColorRange actual), Is.True);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void Unknown_color_names_are_rejected()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportColorNames.TryParsePrimaries("no_such_primaries", out _), Is.False);
            Assert.That(ExportColorNames.TryParseTransfer("no_such_transfer", out _), Is.False);
            Assert.That(ExportColorNames.TryParseSpace("no_such_matrix", out _), Is.False);
            Assert.That(ExportColorNames.TryParseRange("no_such_range", out _), Is.False);
        });
    }

    [Test]
    public void Color_enums_report_ffmpeg_style_lower_case_names()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportColorNames.ToFfmpegName(FFColorPrimaries.BT709), Is.EqualTo("bt709"));
            Assert.That(ExportColorNames.ToFfmpegName(FFColorTransfer.SMPTE2084), Is.EqualTo("smpte2084"));
            Assert.That(ExportColorNames.ToFfmpegName(FFColorTransfer.SMPTEST2084), Is.EqualTo("smpte2084"));
            Assert.That(ExportColorNames.ToFfmpegName(FFColorSpace.BT2020_NCL), Is.EqualTo("bt2020nc"));
            Assert.That(ExportColorNames.ToFfmpegName(FFColorSpace.BT2020_CL), Is.EqualTo("bt2020c"));
            Assert.That(ExportColorNames.ToFfmpegName(FFColorRange.MPEG), Is.EqualTo("mpeg"));
        });
    }

    [Test]
    public async Task Crf_parameter_and_crf_encoder_option_are_rejected()
    {
        string directory = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(320, 180, "settings"));
        RenderTools tools = TestRenderTools.Create(session.CreateManager());

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            Path.Combine(directory, "conflict.mp4"),
            crf: 23,
            encoderOptions: new Dictionary<string, string> { ["crf"] = "20" }
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain("crf"));
        });
    }
}
