namespace Beutl;

// Keeps a file or folder name usable on every platform Beutl runs on.
internal static class PortableFileName
{
    public static bool IsInvalidCharacter(char c) => char.IsControl(c) || "<>:\"/\\|?*".Contains(c);

    public static string RemoveInvalidCharacters(string name) => string.Concat(name.Where(c => !IsInvalidCharacter(c)));

    // Windows reserves these basenames even before multiple extensions.
    public static bool IsWindowsReservedName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (
                stem.Length == 4 && (stem[..3] is "COM" or "LPT") && (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³')
            );
    }
}
