using Beutl.Editor;

namespace Beutl.AgentToolkit.Sessions;

/// <summary>Where the project templates of the host's profile are.</summary>
public sealed class ProjectTemplateLocation(string home)
{
    internal ProjectTemplateFolder Folder { get; } = ProjectTemplateFolder.Of(home);
}
