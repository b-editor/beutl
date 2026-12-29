using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Matting;

// One graph on the graphics card, or on the processor where the card cannot run it, which some graphs find only on some cards.
internal sealed class OnnxGraph(string path) : IDisposable
{
    public string Path => path;

    private static readonly ILogger s_logger = Log.CreateLogger<OnnxGraph>();
    private InferenceSession? _session;
    private bool _isOnGpu;
    private bool _hasFailedOnGpu;

    // Runs on the graphics card when usesGpu says so and it has not failed there before.
    public T Run<T>(bool usesGpu, IReadOnlyDictionary<string, OrtValue> inputs, Func<Func<string, OrtValue>, T> read)
    {
        usesGpu &= !_hasFailedOnGpu;
        if (_session != null && _isOnGpu != usesGpu)
            Close();
        if (usesGpu)
        {
            try
            {
                Open(onGpu: true);
                return Run(inputs, read);
            }
            catch (OnnxRuntimeException ex)
            {
                // Out of video memory for example, which other programs use as well.
                s_logger.LogWarning(ex, "The graphics card failed to run {Graph}; the processor goes on", System.IO.Path.GetFileName(path));
                _hasFailedOnGpu = true;
                Close();
            }
        }

        Open(onGpu: false);
        return Run(inputs, read);
    }

    public void Dispose() => Close();

    private void Open(bool onGpu)
    {
        if (_session != null)
            return;
        _session = OnnxRuntimeLibrary.CreateSession(path, onGpu);
        _isOnGpu = onGpu;
    }

    // First out of the field, as a session that is disposed ends the process when it is run.
    private void Close()
    {
        InferenceSession? session = _session;
        _session = null;
        session?.Dispose();
    }

    private T Run<T>(IReadOnlyDictionary<string, OrtValue> inputs, Func<Func<string, OrtValue>, T> read)
    {
        InferenceSession session = _session!;
        using var options = new RunOptions();
        using IDisposableReadOnlyCollection<OrtValue> outputs = session.Run(options, inputs, session.OutputNames);
        return read(name => outputs[IndexOf(session.OutputNames, name)]);
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] == name)
                return i;
        }

        throw new InvalidOperationException($"The graph has no output named {name}.");
    }
}
