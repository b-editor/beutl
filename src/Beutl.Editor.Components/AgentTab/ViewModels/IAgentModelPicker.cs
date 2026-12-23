using System.ComponentModel;
using Avalonia.Controls;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// What AgentModelPickerView shows and does: the model of an Agent tab's thread, or the one new threads start with, which
// the settings choose.
internal interface IAgentModelPicker : INotifyPropertyChanged
{
    IReadOnlyList<AgentModelProviderRow> ModelProviders { get; }

    // The providers found on this PC that are not set up, and whether the picker leads to the page that sets one up.
    IReadOnlyList<AgentProviderPreset> SetupProviders { get; }

    bool HasSetupProviders { get; }

    bool LeadsToSetup { get; }

    string? ModelSearch { get; set; }

    IReadOnlyList<AgentModelRow> ModelRows { get; }

    AgentModelRow? SelectedModelRow { get; }

    bool ShowMoreModels { get; }

    IReadOnlyList<AgentEffortRow> ModelEfforts { get; }

    AgentEffortRow? SelectedEffortRow { get; }

    // Stands in for the efforts while there are none to choose.
    string EffortHint { get; }

    Task BrowseModelsAsync(AgentProviderChoice provider);

    void ExpandModelList();

    Task ChooseModelAsync(AgentModelRow row);

    Task ChooseEffortAsync(AgentEffortRow row);

    Task OpenAiAgentSettingsAsync(Window owner);
}
