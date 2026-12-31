using Beutl.Extensions.AVFoundation.Decoding;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Html;
using Beutl.Matting;
using Beutl.Matting.Interpolation;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Speech.VoiceIsolation;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>
/// Registers the media decoders of the headless MCP server, which loads no extensions: the engine's
/// built-in decoders (WAV, animated GIF and WebP, APNG), FFmpeg, and AVFoundation on macOS, in the
/// order the app registers them at startup, the browser that draws HTML clips, and the models that remove backgrounds,
/// isolate voices and interpolate the frames of slow videos.
/// </summary>
public static class DecoderRegistration
{
    public static void EnsureRegistered(DecoderRegistry decoders, RuntimeComponentManager components)
    {
        lock (decoders.RegistrationLock)
        {
            BuiltInDecoders.Register(decoders);
            if (!decoders.EnumerateDecoder().OfType<FFmpegDecoderInfo>().Any())
            {
                decoders.Register(new FFmpegDecoderInfo(new FFmpegDecodingSettings()));
            }

            if (OperatingSystem.IsMacOS() && !decoders.EnumerateDecoder().OfType<AVFDecoderInfo>().Any())
            {
                decoders.Register(new AVFDecodingExtension().GetDecoderInfo());
            }

            // HTML clips are drawn by CEF in a worker. Nobody is there to ask, so it is downloaded when a page first needs it.
            decoders.HtmlPages ??= new CefHtmlPageProvider(new AutomaticCefInstallPolicy(components.Register(new CefComponent())));
            decoders.BackgroundMattes ??= MattingHost.Create(components, () => decoders);
            if (decoders.VoiceIsolation is null)
                VoiceIsolationService.Create(components).RegisterTo(decoders);
            if (decoders.FrameInterpolation is null)
                FrameInterpolationService.Create(components, () => decoders).RegisterTo(decoders);
        }
    }
}
