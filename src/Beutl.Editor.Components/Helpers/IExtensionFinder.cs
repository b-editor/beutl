namespace Beutl.Editor.Components.Helpers;

// The way to the extensions on the store, for a view that has nothing to offer for what the user looks for.
internal interface IExtensionFinder
{
    // Opens the window of the extensions with what the store has for keyword.
    void Find(string keyword);
}
