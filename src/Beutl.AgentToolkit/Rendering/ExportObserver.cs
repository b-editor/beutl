using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>Shows the exports agents run to the user of the host, who can stop them there.</summary>
public interface IExportObserver
{
    /// <summary>Begins to show an export of <paramref name="scene"/>, which may still have to wait for its turn.</summary>
    IObservedExport Begin(Scene scene, string outputPath);
}

/// <summary>One export, shown until it is disposed.</summary>
public interface IObservedExport : IDisposable
{
    /// <summary>Cancelled when the user stops the export.</summary>
    CancellationToken StopRequested { get; }

    /// <summary>The export no longer waits for its turn.</summary>
    void Start();

    /// <summary>
    /// The export has got as far as <paramref name="done"/> of <paramref name="total"/>, which it reaches once its file is
    /// in place.
    /// </summary>
    void Report(long done, long total);

    /// <summary>The export has written its file.</summary>
    void Complete();

    /// <summary>The export has failed, and no agent may be waiting to hear of it.</summary>
    void Fail(Exception exception);
}

/// <summary>For a host with nobody to show the exports to, such as the installed MCP server.</summary>
public sealed class UnobservedExports : IExportObserver
{
    public static UnobservedExports Instance { get; } = new();

    private UnobservedExports()
    {
    }

    /// <inheritdoc />
    public IObservedExport Begin(Scene scene, string outputPath) => UnobservedExport.Instance;

    private sealed class UnobservedExport : IObservedExport
    {
        public static UnobservedExport Instance { get; } = new();

        public CancellationToken StopRequested => CancellationToken.None;

        public void Start()
        {
        }

        public void Report(long done, long total)
        {
        }

        public void Complete()
        {
        }

        public void Fail(Exception exception)
        {
        }

        public void Dispose()
        {
        }
    }
}
