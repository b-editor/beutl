using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    // Null when they cannot be read, which the tab then tells.
    internal async Task<AgentInstructionsViewModel?> LoadInstructionsAsync()
    {
        var ct = _lifetime.Token;
        try
        {
            SetError(null);
            return new(await AgentProjectInstructions.LoadAsync(_projectPath, ct), () => _host.Runtime.ReloadInstructions(_projectPath));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
        return null;
    }

    // Leaves it to the user to add to the request and to send it.
    internal Task AskForInstructionsAsync() => PopulateComposerAsync(message: AgentStrings.DraftProjectInstructionsPrompt);
}
