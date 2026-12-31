using Beutl.AgentToolkit.Rendering;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;

namespace Beutl.AgentHost;

// The encoders that the editor has loaded, for the exports of agents, which have one for FFmpeg that needs no editor.
internal sealed class EditorExtensionEncoders(ExtensionProvider extensions) : IExtensionEncoders
{
    public IReadOnlyList<ControllableEncodingExtension> Encoders
        => [.. extensions.GetExtensions<ControllableEncodingExtension>().Where(encoder => encoder is not FFmpegControlledEncodingExtension)];
}
