using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ExportEncoderOption(string Name, string DisplayName, IReadOnlyList<string> FileTypes)
{
    public IReadOnlyList<EncoderSetting>? VideoSettings { get; init; }

    public IReadOnlyList<EncoderSetting>? AudioSettings { get; init; }
}

// Encoder is null when the encoder of the preset is not installed. The size and the rates are null where the scene decides them.
public sealed record ExportPresetOption(string Name, string? FileType, string? Encoder)
{
    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? FrameRate { get; init; }

    public int? SampleRate { get; init; }

    public double? LoudnessLufs { get; init; }
}

public sealed record ExportOptionsResponse(IReadOnlyList<ExportEncoderOption> Encoders, IReadOnlyList<ExportPresetOption> Presets)
{
    // Null for a host that cannot reach any.
    public IReadOnlyList<ExportComputerOption>? Computers { get; init; }
}

public sealed record DeleteExportPresetResponse(string Name);

// What an export can be made with: the encoders, the presets of the export panel, and the other computers of the account.
public sealed partial class RenderTools
{
    [McpServerTool(Name = "list_export_options", ReadOnly = true)]
    [Description("Lists what export_video can use: the encoders with their file types, those of installed extensions included; the presets that the user saved in the export panel; and in a running editor the user's other computers, with whether each can export now. Pass fileType to get the encoders that write it with their own settings, which videoSettings and audioSettings of export_video set. FFmpeg's are not listed, as export_video has parameters for them.")]
    public ValueTask<ToolResult<ExportOptionsResponse>> ListExportOptions(
        [Description("Ending of the file to write, such as '.mov' or '.png'. Omit for every encoder without its settings.")]
        string? fileType = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            EncoderRegistration encoders = videoExporter.Encoders;
            string? file = null;
            if (NormalizeName(fileType, nameof(fileType)) is { } ending)
            {
                file = "export." + ending.TrimStart('.');
                if (encoders.FindAllForOutput(file).Count == 0)
                {
                    throw ReconcileException.Rejected(
                        $"No encoder writes '{Path.GetExtension(file)}' files. These are written: {string.Join(", ", encoders.Encoders.SelectMany(encoder => encoder.SupportExtensions()).Distinct(StringComparer.OrdinalIgnoreCase))}.",
                        nameof(fileType));
                }
            }

            return new ExportOptionsResponse(
                [.. (file is null ? encoders.Encoders : encoders.FindAllForOutput(file)).Select(DescribeEncoder)],
                [.. (presets?.List() ?? []).Select(preset => DescribePreset(preset, encoders))])
            {
                Computers = computers is null ? null : await computers.ListAsync(cancellationToken).ConfigureAwait(false),
            };

            ExportEncoderOption DescribeEncoder(ControllableEncodingExtension encoder)
            {
                var option = new ExportEncoderOption(EncoderRegistration.GetName(encoder), encoder.DisplayName, [.. encoder.SupportExtensions()]);
                if (file is null || encoder is FFmpegHeadlessEncodingExtension) return option;

                EncodingController controller = encoder.CreateController(Path.Combine(Path.GetTempPath(), file));
                return option with
                {
                    VideoSettings = controller.IsVideoEnabled ? EncoderSettingValues.List(controller.VideoSettings) : null,
                    AudioSettings = controller.IsAudioEnabled ? EncoderSettingValues.List(controller.AudioSettings) : null,
                };
            }
        });

    private static ExportPresetOption DescribePreset(ExportPreset preset, EncoderRegistration encoders)
        => new(preset.Name, preset.FileExtension, encoders.FindPersisted(preset.Encoder) is { } encoder ? EncoderRegistration.GetName(encoder) : null)
        {
            Width = preset.Size?.Width,
            Height = preset.Size?.Height,
            FrameRate = preset.FrameRate?.ToDouble(),
            SampleRate = preset.SampleRate,
            LoudnessLufs = preset.Loudness?.Lufs,
        };

    [McpServerTool(Name = "delete_export_preset")]
    [Description("Deletes a preset that the user saved in the export panel, or that savePresetAs of export_video saved. It is gone for every project.")]
    public ToolResult<DeleteExportPresetResponse> DeleteExportPreset(
        [Description("Name of the preset, from list_export_options.")]
        string name)
        => Execute(() =>
        {
            if (!RequirePresets(nameof(name)).Delete(RequirePreset(name, nameof(name)).Name)) throw NoPreset(name, nameof(name));

            return new DeleteExportPresetResponse(name);
        });

    private IExportPresets RequirePresets(string parameter)
        => presets ?? throw ReconcileException.Rejected("This host has no export presets.", parameter);

    private ExportPreset RequirePreset(string name, string parameter)
    {
        ExportPreset[] all = [.. RequirePresets(parameter).List()];
        return all.FirstOrDefault(preset => preset.Name == name)
               ?? all.FirstOrDefault(preset => string.Equals(preset.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw NoPreset(name, parameter);
    }

    private static ReconcileException NoPreset(string name, string parameter)
        => ReconcileException.Rejected($"There is no export preset '{name}'.", parameter, "list_export_options lists the presets.");

    // The only encoder that the export may use, or null when any that supports the file will do.
    private ControllableEncodingExtension? ChooseEncoder(
        string? encoder, ExportPreset? preset, ExportEncoderSettings? ffmpeg, bool hasOwnSettings, string outputPath)
    {
        ControllableEncodingExtension? chosen = NormalizeName(encoder, nameof(encoder)) is { } name ? videoExporter.Encoders.Require(name, outputPath)
            : preset is not null ? videoExporter.Encoders.RequireOf(preset, outputPath)
            // Settings mean one encoder, which is the one that would export without them.
            : hasOwnSettings && ffmpeg is null ? FindFirst(outputPath)
            : null;
        if (ffmpeg is not null && chosen is not null and not FFmpegHeadlessEncodingExtension)
        {
            throw ReconcileException.Rejected(
                $"The FFmpeg settings, such as videoCodec and encoderOptions, do not apply to {EncoderRegistration.GetName(chosen)}.", nameof(encoder),
                "Set those of this encoder with videoSettings and audioSettings; list_export_options with fileType lists them.");
        }

        return chosen;
    }

    private ControllableEncodingExtension? FindFirst(string outputPath)
    {
        IReadOnlyList<ControllableEncodingExtension> encoders = videoExporter.Encoders.FindAllForOutput(outputPath);
        return encoders.FirstOrDefault(static encoder => encoder is not FFmpegHeadlessEncodingExtension
                                                         || FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
               ?? encoders.FirstOrDefault();
    }

    // The factors that the panel has.
    private static bool IsPresetScale(float renderScale) => renderScale is 1 or 2 or 4;

    // What the export panel would save with these settings.
    private static ExportPreset CreatePreset(
        string name, Scene scene, ControllableEncodingExtension encoder, EncodingController controller, ExportOutputOptions options, float renderScale)
    {
        var settings = new JsonObject
        {
            [ExportPresetFormat.Encoder] = EncoderRegistration.GetPersistedType(encoder),
            [ExportPresetFormat.Video] = EncoderSettingsJson.Serialize(controller.VideoSettings),
            [ExportPresetFormat.Audio] = EncoderSettingsJson.Serialize(controller.AudioSettings),
            [ExportPresetFormat.Supersampling] = IsPresetScale(renderScale) ? (int)renderScale : 1,
            [ExportPresetFormat.FileExtension] = Path.GetExtension(controller.OutputFile),
        };
        if (options.Fit != FrameFitMode.Letterbox) settings[ExportPresetFormat.FrameFit] = options.Fit.ToString();
        if (options.Loudness is { } loudness)
        {
            settings[ExportPresetFormat.Loudness] = loudness.Lufs;
            settings[ExportPresetFormat.PeakLimit] = loudness.PeakLimitDb;
        }

        if (controller.VideoSettings.DestinationSize.Value != scene.FrameSize.Value || controller.VideoSettings.FrameRate.Value != scene.GetFrameRate())
            settings[ExportPresetFormat.AppliesFrameSizeAndRates] = true;
        if (controller.AudioSettings.SampleRate.Value != scene.GetSampleRate()) settings[ExportPresetFormat.AppliesSampleRate] = true;
        if (controller.AudioSettings.Channels.Value != scene.GetChannelLayout().ChannelCount) settings[ExportPresetFormat.AppliesChannels] = true;
        return new ExportPreset(name, settings);
    }

    // The other computer gets a copy, so nothing here waits for it, and neither the project nor the slot for renders is held.
    private async Task<ExportVideoResult> ExportOnComputerAsync(
        ComputerExportRequest request, Func<string, CancellationToken, ExportVideoResponse> complete, bool background, CancellationToken cancellationToken)
    {
        IExportComputers owner = computers!;
        if (!background)
            return new ExportVideoResult("completed", null, await RunAsync(RenderJobProgressReporter.Ignored, cancellationToken).ConfigureAwait(false));

        // Whatever stands in its way is told by the job, as finding it out takes a while.
        string jobId = renderJobs.Enqueue(
            "export", async (progress, token) => JsonSerializer.SerializeToNode(await RunAsync(progress, token).ConfigureAwait(false), JsonSerializerOptions.Web)!,
            System.Reactive.Disposables.Disposable.Empty, usesRenderSlot: false);
        return new ExportVideoResult("running", jobId, null);

        async Task<ExportVideoResponse> RunAsync(RenderJobProgressReporter progress, CancellationToken token)
        {
            ComputerExportResult result = await owner.ExportAsync(
                request, (stage, ratio) => progress.Report((int)(Math.Clamp(ratio, 0, 1) * 100), 100, stage), token).ConfigureAwait(false);
            return complete(result.File, token) with { Computer = request.Computer, FileCount = result.FileCount > 1 ? result.FileCount : null };
        }
    }
}
