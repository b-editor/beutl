using Beutl.Agents;
using Beutl.Logging;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// The project's instructions while they are edited.
internal sealed class AgentInstructionsViewModel(AgentProjectInstructions instructions, Action saved) : AgentBindable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentInstructionsViewModel>();
    private bool _replaces;

    public string Text
    {
        get;
        set
        {
            if (Set(ref field, value ?? string.Empty))
                Notify(nameof(IsEmpty), nameof(CanSave));
        }
    } = instructions.Text;

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
    public bool IsChanged => Text.ReplaceLineEndings("\n") != instructions.Text;
    public bool CanSave => IsChanged || (ImportsIntoClaudeFile && !IsEmpty);

    public bool IsHiddenFromClaudeCode => instructions.IsHiddenFromClaudeCode;
    public bool ImportsIntoClaudeFile
    {
        get;
        set
        {
            if (Set(ref field, value))
                Notify(nameof(CanSave));
        }
    } = instructions.IsHiddenFromClaudeCode;

    // Why the instructions could not be saved.
    public string? Problem { get; private set => Set(ref field, value); }

    public async Task<bool> SaveAsync()
    {
        try
        {
            if (!_replaces && await instructions.IsChangedElsewhereAsync())
            {
                _replaces = true;
                Problem = AgentStrings.ProjectInstructionsChanged;
                return false;
            }
            await instructions.SaveAsync(Text, ImportsIntoClaudeFile && !IsEmpty);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not save the instructions of a project.");
            Problem = ex.Message;
            return false;
        }
        saved();
        return true;
    }
}
