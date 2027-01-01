using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.Helpers;

// The preview's part in matching colors: it shows two elements beside each other, and clicks on the same thing in both tell how
// light the second one has to be.
internal interface IPreviewColorMatcher
{
    // The targets take the colors of the reference once the user is done. The first of them is the one that is shown.
    void StartColorMatch(Element reference, IReadOnlyList<Element> targets);
}
