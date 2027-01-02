using System.Text.Json.Nodes;
using Beutl.Editor.Components.DockLayoutTab;

namespace Beutl.Editor.Components.Helpers;

// The editor's dock, for tool tabs that save, apply or reset its layout.
internal interface IToolDockHost
{
    // Whether the editor of the dock is open. Its tabs close with it, and nothing is to be edited in it after that.
    bool IsEditorOpen { get; }

    // The dock's layout, and whether the project list is open with it.
    JsonObject CaptureLayout();

    // Lays the dock out as a captured layout, and opens or closes the project list as the layout keeps it.
    bool ApplyLayout(JsonObject layout);

    // Lays the dock out as layout, with the tools it holds, and opens or closes the project list as the layout has it.
    void ApplyBuiltInLayout(BuiltInDockLayout layout);

    void ResetLayout();

    // Opens the tool behind the tab in front of its dock, or in front when there is none.
    bool OpenBehind(IToolContext tool);

    // Disables closing the tool's tab until the result is disposed, for work that must not lose its tab.
    IDisposable KeepOpen(IToolContext tool);
}
