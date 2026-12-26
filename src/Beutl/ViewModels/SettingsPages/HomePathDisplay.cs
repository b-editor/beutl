using System.Text.RegularExpressions;
using Avalonia.Data.Converters;

namespace Beutl.ViewModels.SettingsPages;

// Writes the user's own folder as "~" where a path is shown, as a shell does. Windows has no such name for it.
internal static class HomePathDisplay
{
    public static readonly IValueConverter Converter = new FuncValueConverter<string?, string?>(text =>
        text is null ? null : Shorten(text)
    );

    public static string Shorten(string text)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Only where a path starts: a copy of the folder on another drive ends in the same names.
        return OperatingSystem.IsWindows() || home.Length <= 1
            ? text
            : Regex.Replace(text, @"(?<![\w./)-])" + Regex.Escape(home) + "/", "~/");
    }
}
