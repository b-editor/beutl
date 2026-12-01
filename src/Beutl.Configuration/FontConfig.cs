using System.Collections.ObjectModel;
using Beutl.Serialization;

namespace Beutl.Configuration;

// Font folders are paths on this machine.
[SyncScope(SettingSyncScope.NotSynced)]
public sealed class FontConfig : ConfigurationBase
{
    public FontConfig()
    {
        FontDirectories.CollectionChanged += (_, _) => OnChanged();
    }

    public ObservableCollection<string> FontDirectories { get; } = CreateDefaultFontDirectories();

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        if (!TryReadValue(context, nameof(FontDirectories), out string[]? read))
            return;

        string[] array = read ?? [];
        string[] fontDirs = [.. FontDirectories];

        foreach (string item in array.Except(fontDirs))
        {
            FontDirectories.Add(item);
        }

        foreach (string item in fontDirs.Except(array))
        {
            FontDirectories.Remove(item);
        }
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue(nameof(FontDirectories), FontDirectories);
    }

    private static ObservableCollection<string> CreateDefaultFontDirectories()
    {
        static IEnumerable<string> Windows()
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return $"{user}\\AppData\\Local\\Microsoft\\Windows\\Fonts";
            yield return "C:\\Windows\\Fonts";
        }

        static IEnumerable<string> Linux()
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return "/usr/local/share/fonts";
            yield return "/usr/share/fonts";
            yield return $"{user}/.local/share/fonts/";
        }

        static IEnumerable<string> MacOS()
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return "/System/Library/Fonts";
            yield return "/Library/Fonts";
            yield return $"{user}/Library/Fonts";
        }

        IEnumerable<string>? e = null;
        if (OperatingSystem.IsWindows())
        {
            e = Windows();
        }
        else if (OperatingSystem.IsLinux())
        {
            e = Linux();
        }
        else if (OperatingSystem.IsMacOS())
        {
            e = MacOS();
        }

        return e != null ? [.. e] : [];
    }
}
