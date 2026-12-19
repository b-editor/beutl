namespace Beutl.Html;

/// <summary>Finds the installed CEF the HTML renderer runs on.</summary>
public static class CefInstallation
{
    /// <summary>The environment variable that names a CEF folder to use in place of the installed one, for development and tests.</summary>
    public const string OverrideVariable = "BEUTL_CEF_DIR";

    /// <summary>The folder of a complete CEF installation, or null when there is none.</summary>
    public static string? FindInstalledRoot()
    {
        string? overridden = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrEmpty(overridden))
        {
            return CefLayout.IsComplete(overridden) ? overridden : null;
        }

        if (!CefInstaller.IsSupported)
        {
            return null;
        }

        var installer = new CefInstaller();
        return installer.IsInstalled ? installer.InstallDirectory : null;
    }
}
