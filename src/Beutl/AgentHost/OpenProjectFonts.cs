using Avalonia.Threading;
using Beutl.AgentToolkit.Sessions;
using Beutl.Services;

namespace Beutl.AgentHost;

internal sealed class OpenProjectFonts(ProjectService projectService) : IOpenProjectFonts
{
    public Media.FontManager? Fonts
    {
        get
        {
            // Read the request's turn before crossing to the thread that owns the sessions.
            string? file = AgentTurnHistoryTracker.RequestTurn?.ProjectFile;
            return Dispatcher.UIThread.Invoke(() =>
                (file is null ? null : projectService.Sessions.Find(file)?.ProjectFonts) ?? projectService.ProjectFonts);
        }
    }
}
