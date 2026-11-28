using System.Text.Json;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed class AgentSurfaceItem(
    Guid? turnId,
    string toolCallId,
    string sourceToolName,
    AgentUiSurface surface,
    string? projectDirectory = null) : AgentTimelineItemViewModel(turnId)
{
    public string ToolCallId { get; } = toolCallId;
    public string SourceToolName { get; } = sourceToolName;
    public AgentUiSurface Surface { get; private set => Set(ref field, value); } = surface;
    // Relative card image paths resolve against this, as relative Markdown image paths do.
    public string? ProjectDirectory { get; } = projectDirectory;
    public AgentUiSurfaceChoices Choices { get; } = new();

    public void UpdateSurface(AgentUiSurface surface) => Surface = surface;
}

// The options the user applied on one card: the latest per optionGallery. Option ids are unique within a surface, so the
// ids alone say which gallery each choice belongs to. A card holds at most one form, so it has one form result.
internal sealed class AgentUiSurfaceChoices
{
    private readonly List<string> _chosen = [];

    public event Action? Changed;

    // How the user finished the card's form, or null while it is still open.
    public AgentUiFormResult? FormResult { get; private set; }

    // A form is finished once; a later result, such as a second line of the same thread, is ignored.
    public void CompleteForm(AgentUiFormResult result)
    {
        if (FormResult is not null)
            return;
        FormResult = result;
        Changed?.Invoke();
    }

    public string? GetChosenOptionId(AgentUiOptionGalleryNode gallery)
    {
        for (int i = _chosen.Count - 1; i >= 0; i--)
        {
            string id = _chosen[i];
            if (gallery.Options.Any(option => option.Id == id))
                return id;
        }
        return null;
    }

    public void Choose(string optionId)
    {
        if (_chosen.Count > 0 && _chosen[^1] == optionId)
            return;
        _chosen.Remove(optionId);
        _chosen.Add(optionId);
        Changed?.Invoke();
    }
}

// The submitted answers of a form, an object keyed by field id, or Skipped with no answers.
internal sealed record AgentUiFormResult(bool Skipped, JsonElement? Values)
{
    public static AgentUiFormResult Skip() => new(true, null);

    public static AgentUiFormResult Submit(JsonElement values) => new(false, values);
}
