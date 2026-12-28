// https://github.com/AvaloniaUI/Avalonia.Essentials/blob/main/src/Preferences/Preferences.uwp.cs

namespace Beutl.Configuration;

public static class Preferences
{
    static Preferences()
    {
        DefaultStore = new DefaultPreferences(HomeLayout.GetPath(HomeLayout.Preferences));
    }

    public static IPreferences Default => DefaultStore;

    // Default, with what settings sync (#5190) needs beyond IPreferences.
    internal static DefaultPreferences DefaultStore { get; }
}
