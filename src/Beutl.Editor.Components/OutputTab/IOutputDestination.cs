namespace Beutl.Editor.Components.OutputTab;

// An output context that names the file it publishes to, so the host can keep two exports off one destination.
internal interface IOutputDestination
{
    // The file the output writes, or null while the context has none.
    string? DestinationFile { get; }
}
