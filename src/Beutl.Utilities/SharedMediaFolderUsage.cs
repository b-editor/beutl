using System.Collections.Concurrent;

namespace Beutl.Serialization;

// The shared media folder names a project's files reference or write. Element files are read in parallel, so additions
// are safe from several threads at once.
internal sealed class SharedMediaFolderUsage
{
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.Ordinal);

    public void Add(string name)
    {
        if (SharedMediaFolders.IsValidName(name))
        {
            _names.TryAdd(name, 0);
        }
    }

    public string[] Names => [.. _names.Keys.Order(StringComparer.Ordinal)];
}
