namespace Beutl.Services;

/// <summary>
/// A registration of library items added together, such as a configured set an extension rebuilds when its
/// definitions change. Only the items added through this registration can be replaced or removed through it.
/// </summary>
public sealed class LibraryItemRegistration : IDisposable
{
    private readonly LibraryService _library;

    internal LibraryItemRegistration(LibraryService library)
    {
        _library = library;
    }

    /// <summary>
    /// Replaces the items this registration added with <paramref name="items"/> in one library change.
    /// Items of other registrations, built-in items and legacy registrations stay in the library.
    /// </summary>
    public void Replace(IEnumerable<LibraryItem> items)
    {
        _library.ReplaceItems(this, items);
    }

    /// <summary>Removes only the items this registration added.</summary>
    public void Remove()
    {
        _library.RemoveItems(this);
    }

    public void Dispose()
    {
        Remove();
    }
}
