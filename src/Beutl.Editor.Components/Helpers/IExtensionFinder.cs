namespace Beutl.Editor.Components.Helpers;

// The way to the extensions and the updates of Beutl, for a view that lacks what the user looks for.
internal interface IExtensionFinder
{
    // Opens the window of the extensions with what the store has for keyword.
    void Find(string keyword);

    // The name of an extension that is on this computer, or null.
    string? FindInstalledName(string packageId);

    // The name that the store has for an extension, or null when it has no such extension. Throws when the store cannot be asked.
    Task<string?> FindNameAsync(string packageId, CancellationToken cancellationToken);

    // Opens the page of the extension, or the list of those on this computer for one of them.
    void Show(string packageId);

    void CheckForUpdates();
}
