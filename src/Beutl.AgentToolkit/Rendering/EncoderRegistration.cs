using Beutl.AgentToolkit.Reconciliation;
using Beutl.Extensibility;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>The encoders of the installed extensions that are loaded now, beside those that exports have anyway.</summary>
public interface IExtensionEncoders
{
    IReadOnlyList<ControllableEncodingExtension> Encoders { get; }
}

public sealed class EncoderRegistration
{
    private readonly Lazy<IReadOnlyList<ControllableEncodingExtension>> _encoders;
    private readonly IExtensionEncoders? _extensions;

    public EncoderRegistration(IServiceProvider services)
    {
        _encoders = new(() => Register(new ExtensionContext(services)));
        _extensions = services.GetService<IExtensionEncoders>();
    }

    // Test hook: uses the given encoders instead of the registered extensions.
    internal EncoderRegistration(params ControllableEncodingExtension[] encoders)
    {
        ArgumentNullException.ThrowIfNull(encoders);
        IReadOnlyList<ControllableEncodingExtension> registered = encoders.ToArray();
        _encoders = new(() => registered);
    }

    // Those of extensions come last: one of them exports where the others do not support the container or cannot run.
    public IReadOnlyList<ControllableEncodingExtension> Encoders => _extensions is null
        ? _encoders.Value
        : [.. _encoders.Value, .. _extensions.Encoders.Where(encoder => _encoders.Value.All(own => own.GetType() != encoder.GetType()))];

    // Every encoder that supports the container, in registration order, so a caller can fall back
    // to the next one when the preferred encoder's runtime (e.g. FFmpeg's native libs) is missing.
    public IReadOnlyList<ControllableEncodingExtension> FindAllForOutput(string outputPath)
    {
        return Encoders.Where(encoder => encoder.IsSupported(outputPath)).ToArray();
    }

    // The name that tools take and report.
    internal static string GetName(ControllableEncodingExtension encoder) => encoder switch
    {
        FFmpegHeadlessEncodingExtension => "FFmpeg",
        AVFEncodingExtension => "AVFoundation",
        _ => encoder.GetType().Name,
    };

    // The encoder of that name for the container. The name that the user sees will do too.
    internal ControllableEncodingExtension Require(string name, string outputPath)
    {
        IReadOnlyList<ControllableEncodingExtension> encoders = Encoders;
        ControllableEncodingExtension[] named =
        [
            .. encoders.Where(encoder => IsName(GetName(encoder)) || IsName(encoder.DisplayName) || IsName(GetPersistedType(encoder))),
        ];
        if (named.Length == 0)
        {
            throw ReconcileException.Rejected(
                $"There is no encoder '{name}'. There are: {string.Join(", ", encoders.Select(GetName))}.", "encoder",
                "list_export_options lists the encoders with their file types.");
        }

        return named.FirstOrDefault(encoder => encoder.IsSupported(outputPath)) ?? throw NoFileType(named[0], outputPath);

        bool IsName(string own) => string.Equals(own, name.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    // The encoder that a preset names.
    internal ControllableEncodingExtension RequireOf(ExportPreset preset, string outputPath)
    {
        ControllableEncodingExtension encoder = FindPersisted(preset.Encoder) ?? throw ReconcileException.Rejected(
            $"The preset '{preset.Name}' uses an encoder that is not installed: {preset.Encoder ?? "none is named"}.", "preset",
            "Install the extension that has it, or pass encoder to use the preset's settings that apply to another one.");
        return encoder.IsSupported(outputPath) ? encoder : throw NoFileType(encoder, outputPath);
    }

    internal ControllableEncodingExtension? FindPersisted(string? type)
        => type is null ? null
            : Encoders.FirstOrDefault(encoder => GetPersistedType(encoder) == type)
              // One that was renamed since is found by its former name.
              ?? (TypeFormat.ToType(type) is { } found
                  ? Encoders.FirstOrDefault(encoder => encoder.GetType() == found || GetPersistedType(encoder) == TypeFormat.ToString(found))
                  : type.EndsWith(":FFmpegControlledEncodingExtension", StringComparison.Ordinal) ? Encoders.OfType<FFmpegHeadlessEncodingExtension>().FirstOrDefault()
                  : null);

    // What a preset of the export panel calls the encoder.
    internal static string GetPersistedType(ControllableEncodingExtension encoder)
        => encoder is FFmpegHeadlessEncodingExtension ? ExportPresetFormat.FFmpegEncoder : TypeFormat.ToString(encoder.GetType());

    private static ReconcileException NoFileType(ControllableEncodingExtension encoder, string outputPath)
        => ReconcileException.Rejected(
            $"{GetName(encoder)} does not write '{Path.GetExtension(outputPath)}' files. It writes: {string.Join(", ", encoder.SupportExtensions())}.",
            "outputPath");

    private static IReadOnlyList<ControllableEncodingExtension> Register(IExtensionContext context)
    {
        var encoders = new List<ControllableEncodingExtension>
        {
            new FFmpegHeadlessEncodingExtension()
        };

        if (OperatingSystem.IsMacOS())
        {
            encoders.Add(new AVFEncodingExtension());
        }

        foreach (ControllableEncodingExtension encoder in encoders)
        {
            encoder.Load(context);
        }

        return encoders;
    }
}
