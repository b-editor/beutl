using Beutl.Editor.Components.OutputTab;
using Beutl.FFmpegIpc;

namespace Beutl.Services;

internal static class ExportFailures
{
    // What to tell the user of a failed export, or null for what the exception says.
    public static string? Describe(Exception failure)
        => OutputFailureText.Describe(failure)
           ?? (failure is not FFmpegWorkerException worker ? null : FFmpegErrorMessageMapper.TryClassify(worker.FFmpegErrorCode) switch
           {
               FFmpegErrorKind.InvalidData => MessageStrings.FFmpegErrorInvalidData,
               FFmpegErrorKind.DecoderNotFound => MessageStrings.FFmpegErrorDecoderNotFound,
               FFmpegErrorKind.DemuxerNotFound => MessageStrings.FFmpegErrorDemuxerNotFound,
               FFmpegErrorKind.ProtocolNotFound => MessageStrings.FFmpegErrorProtocolNotFound,
               FFmpegErrorKind.StreamNotFound => MessageStrings.FFmpegErrorStreamNotFound,
               _ => null,
           });
}
