namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

// What the property menu of a scene input row runs, without knowing the list the row sits in.
internal interface ISceneInputCommands
{
    string Name { get; }

    void Rename(string? name);

    void Delete();

    void ConnectProperties();

    SceneInputConnectionsViewModel CreateConnections();
}
