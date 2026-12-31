namespace Beutl.Audio.VoiceIsolation;

// Isolates voices for Effects.NoiseReductionEffect. A host that has a model for it registers one in the DecoderRegistry.
internal interface IVoiceIsolationProvider
{
    // False where the model cannot run at all, as on a Mac with an Intel processor. It never changes.
    bool IsAvailable { get; }

    // Whether TryCreate gives isolators.
    bool IsReady { get; }

    // Null while the model is not there. Asking for it has it downloaded, unless the user stopped that.
    IVoiceIsolator? TryCreate();

    // Waits until the model is there, for a render that writes its output. Throws a VoiceIsolationException when it cannot be had.
    Task PrepareAsync(IProgress<VoiceIsolationProgress>? progress, CancellationToken cancellationToken);
}

internal readonly record struct VoiceIsolationProgress(long DownloadedBytes, long DownloadSize);

// The message is for the log. What the user reads is told by who catches it.
internal sealed class VoiceIsolationException(string message, Exception? innerException = null) : Exception(message, innerException);
