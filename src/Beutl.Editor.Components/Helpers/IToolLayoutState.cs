using System.Text.Json.Nodes;

namespace Beutl.Editor.Components.Helpers;

// The part of a tool's state that belongs to the dock layout, such as the width of a column, and not to the scene. A
// captured layout keeps this part alone, so a saved layout and a new scene open the tool as it was arranged.
internal interface IToolLayoutState
{
    void ReadLayout(JsonObject json);

    void WriteLayout(JsonObject json);
}
