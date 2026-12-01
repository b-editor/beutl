using System.Text.Json.Nodes;
using Beutl.Editor.Components.DockLayoutTab;

namespace Beutl.Editor.Components.Helpers;

// The editor's dock, for tool tabs that save, apply or reset its layout.
internal interface IToolDockHost
{
    JsonObject CaptureLayout();

    bool ApplyLayout(JsonObject layout);

    // Lays the dock out as layout, with the tools it holds, and opens the project list when the layout keeps it open.
    void ApplyBuiltInLayout(BuiltInDockLayout layout);

    void ResetLayout();

    // Disables closing the tool's tab until the result is disposed, for work that must not lose its tab.
    IDisposable KeepOpen(IToolContext tool);
}
