using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Beutl.Editor.Services.Narration;

// Windows asks nobody about an app without a package. The user can turn the microphone off for all of them, and it is silent then.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "The registry is on Windows only; CI collects coverage on Linux.")]
internal static class WindowsMicrophoneAccess
{
    private const string Consent = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    // The switch for the computer, that for the apps of the user, and that for those without a package.
    public static bool IsDenied => Says(Registry.LocalMachine, Consent) || Says(Registry.CurrentUser, Consent) || Says(Registry.CurrentUser, Consent + @"\NonPackaged");

    private static bool Says(RegistryKey root, string path)
    {
        using RegistryKey? key = root.OpenSubKey(path);
        return key?.GetValue("Value") as string == "Deny";
    }
}
