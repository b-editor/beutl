using System.IO.Pipes;

namespace Beutl.Html.Tests;

/// <summary>
/// Gives this test process another temporary folder (<c>TMPDIR</c>) for a while: to the workers it starts, and to everything that
/// asks for it.
/// </summary>
/// <remarks>
/// .NET reads the temporary folder once for its pipes, when the first one is made, and keeps it for the whole run. A pipe is made
/// before the folder is changed, so that a long folder is not what the pipes of the tests after this one are left with.
/// </remarks>
internal sealed class TemporaryFolderScope : IDisposable
{
    private readonly string? _previous;

    public TemporaryFolderScope(string folder)
    {
        try
        {
            using var warm = new NamedPipeServerStream(
                "beutl-warm-" + Guid.NewGuid().ToString("N")[..16],
                PipeDirection.InOut,
                1
            );
        }
        catch (ArgumentOutOfRangeException)
        {
            // The folder of this whole run is already too long for a pipe, and that is the one .NET has read.
        }

        _previous = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", folder);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("TMPDIR", _previous);
}
