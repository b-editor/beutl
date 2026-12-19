using Beutl.Serialization;

namespace Beutl.Services;

// The naming rules shared by the service and the settings page: a folder is named after itself, names a clash by
// numbering it, and a path already registered keeps its name.
internal static class SharedMediaFolderNaming
{
    internal static string Add(IDictionary<string, string> folders, string folderPath)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string path = Normalize(folderPath);
        foreach ((string existingName, string existingPath) in folders)
        {
            if (string.Equals(Normalize(existingPath), path, PathBoundary.Comparison))
                return existingName;
        }

        string baseName = SanitizeName(Path.GetFileName(path));
        string name = baseName;
        for (int suffix = 2; folders.ContainsKey(name); suffix++)
        {
            string tail = $" {suffix}";
            name = baseName.Length + tail.Length <= 255
                ? baseName + tail
                : baseName[..(255 - tail.Length)] + tail;
        }

        folders[name] = path;
        return name;
    }

    internal static void SetLocation(IDictionary<string, string> folders, string name, string folderPath)
    {
        ArgumentNullException.ThrowIfNull(folders);
        if (!SharedMediaFolders.IsValidName(name))
            throw new ArgumentException($"Invalid shared media folder name: '{name}'.", nameof(name));
        if (string.IsNullOrWhiteSpace(folderPath) || !Path.IsPathFullyQualified(folderPath))
            throw new ArgumentException("The folder path must be fully qualified.", nameof(folderPath));

        folders[name] = Normalize(folderPath);
    }

    internal static string Normalize(string folderPath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));

    internal static string SanitizeName(string name)
    {
        char[] chars = (name.Length > 255 ? name[..255] : name).ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c < '\u0020' || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                chars[i] = '_';
        }

        string result = new string(chars).TrimEnd('.', ' ');
        return result.Length == 0 || result is "." or ".." ? "_" : result;
    }
}
