using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// The Linux launchers' icon (#5458). The integration is plain file work, so these run on every OS with temporary
// folders for the system's files and the user's data directory.
#pragma warning disable CA1416 // LinuxAppIconIntegration is Linux-only in the app; nothing here is.
[TestFixture]
public sealed class LinuxAppIconIntegrationTests
{
    private static readonly byte[] s_light = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3];
    private static readonly DateTime s_old = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    // The deb's beutl.desktop, with \n written out so that a checkout with CRLF cannot change it.
    private const string SystemDesktopFile =
        "[Desktop Entry]\nName=Beutl\nComment=video editor\nExec=/usr/bin/beutl %U\n"
        + "Icon=/usr/share/pixmaps/beutl_icon.png\nTerminal=false\nType=Application\nCategories=GNOME;Utility;\n"
        + "MimeType=x-scheme-handler/beutl;\n";

    private string _temp = null!;
    private string _root = null!;
    private string _home = null!;

    [SetUp]
    public void SetUp()
    {
        // A space in the path, as a home directory may have.
        _temp = Path.Combine(Path.GetTempPath(), "beutl app icon " + Guid.NewGuid().ToString("N"));
        _root = Directory.CreateDirectory(Path.Combine(_temp, "root")).FullName;
        _home = Directory.CreateDirectory(Path.Combine(_temp, "home")).FullName;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_temp, true);

    private string UserData => Path.Combine(_home, ".local", "share");

    private static string FlatpakIcon(string dataHome) =>
        Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", "net.beditor.Beutl.png");

    private static string DebianIcon(string dataHome) =>
        Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", "beutl-light.png");

    private static string Override(string dataHome) => Path.Combine(dataHome, "applications", "beutl.desktop");

    private string SystemFile => Path.Combine(_root, "usr", "share", "applications", "beutl.desktop");

    [TestCase(false)]
    [TestCase(true)]
    public void Flatpak_light_puts_the_light_tile_where_the_host_looks_first(bool hostSetsXdgDataHome)
    {
        string dataHome = hostSetsXdgDataHome ? Path.Combine(_temp, "host data") : UserData;
        LinuxAppIconIntegration integration = Flatpak(hostSetsXdgDataHome ? dataHome : null);
        string theme = Path.Combine(dataHome, "icons", "hicolor");
        // 256x256/apps is there already, so only the integration can move the theme directory's time.
        Directory.CreateDirectory(Path.GetDirectoryName(FlatpakIcon(dataHome))!);
        Directory.SetLastWriteTimeUtc(theme, s_old);

        integration.Apply(AppIconVariant.Light);

        Assert.Multiple(() =>
        {
            Assert.That(integration.Launcher, Is.EqualTo(LinuxAppLauncher.Flatpak));
            Assert.That(File.ReadAllBytes(FlatpakIcon(dataHome)), Is.EqualTo(s_light));
            Assert.That(
                Directory.GetLastWriteTimeUtc(theme),
                Is.GreaterThan(s_old),
                "A stale icon-theme.cache is no longer trusted."
            );
            Assert.That(
                Directory.Exists(SandboxData),
                Is.False,
                "The sandbox's own data directory is no one's launcher."
            );
            Assert.That(
                Directory.GetFiles(Path.GetDirectoryName(FlatpakIcon(dataHome))!),
                Has.Length.EqualTo(1),
                "No temporary file is left."
            );
        });
    }

    [Test]
    public void Flatpak_dark_removes_the_light_tile()
    {
        LinuxAppIconIntegration integration = Flatpak();
        integration.Apply(AppIconVariant.Light);
        string theme = Path.Combine(UserData, "icons", "hicolor");
        Directory.SetLastWriteTimeUtc(theme, s_old);

        integration.Apply(AppIconVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(FlatpakIcon(UserData)), Is.False);
            Assert.That(Directory.GetLastWriteTimeUtc(theme), Is.GreaterThan(s_old));
        });
    }

    [Test]
    public void Flatpak_leaves_an_icon_of_the_users_alone()
    {
        LinuxAppIconIntegration integration = Flatpak();
        byte[] theirs = [1, 2, 3, 4];
        Directory.CreateDirectory(Path.GetDirectoryName(FlatpakIcon(UserData))!);
        File.WriteAllBytes(FlatpakIcon(UserData), theirs);

        integration.Apply(AppIconVariant.Light);
        Assert.That(File.ReadAllBytes(FlatpakIcon(UserData)), Is.EqualTo(theirs), "Light");

        integration.Apply(AppIconVariant.Dark);
        Assert.That(File.ReadAllBytes(FlatpakIcon(UserData)), Is.EqualTo(theirs), "Dark");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Deb_light_writes_the_system_file_with_the_light_icon_and_the_marker(bool setsXdgDataHome)
    {
        string dataHome = setsXdgDataHome ? Path.Combine(_temp, "xdg data") : UserData;
        LinuxAppIconIntegration integration = Debian(setsXdgDataHome ? dataHome : null);

        integration.Apply(AppIconVariant.Light);

        // Icon= names the light tile, with the desktop entry spec's escape for a backslash in a Windows test path.
        // The marker and TryExec= follow it; every other line is the system's.
        string icon = DebianIcon(dataHome).Replace("\\", "\\\\");
        string expected = SystemDesktopFile.Replace(
            "Icon=/usr/share/pixmaps/beutl_icon.png\n",
            $"Icon={icon}\nX-Beutl-AppIconOverride=true\nTryExec=/usr/bin/beutl\n"
        );
        Assert.Multiple(() =>
        {
            Assert.That(integration.Launcher, Is.EqualTo(LinuxAppLauncher.Debian));
            Assert.That(
                File.ReadAllBytes(Override(dataHome)),
                Is.EqualTo(System.Text.Encoding.UTF8.GetBytes(expected)),
                "No BOM either."
            );
            Assert.That(File.ReadAllBytes(DebianIcon(dataHome)), Is.EqualTo(s_light));
            Assert.That(File.ReadAllText(SystemFile), Is.EqualTo(SystemDesktopFile));
        });
    }

    [Test]
    public void Deb_light_follows_the_system_file()
    {
        LinuxAppIconIntegration integration = Debian();
        integration.Apply(AppIconVariant.Light);

        // A package update changes Exec= and adds an action; Beutl starts again with Light.
        File.WriteAllText(
            SystemFile,
            SystemDesktopFile.Replace("%U", "--new %U")
                + "\n[Desktop Action New]\nName=New\nExec=/usr/bin/beutl --new\nIcon=new\n"
        );
        integration.Apply(AppIconVariant.Light);

        string written = File.ReadAllText(Override(UserData));
        Assert.Multiple(() =>
        {
            Assert.That(written, Does.Contain("\nExec=/usr/bin/beutl --new %U\n"));
            Assert.That(
                written,
                Does.EndWith("\n[Desktop Action New]\nName=New\nExec=/usr/bin/beutl --new\nIcon=new\n"),
                "Only [Desktop Entry]'s icon changes."
            );
        });
    }

    [Test]
    public void Deb_dark_removes_the_marked_override_and_its_icon()
    {
        LinuxAppIconIntegration integration = Debian();
        integration.Apply(AppIconVariant.Light);

        integration.Apply(AppIconVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Override(UserData)), Is.False);
            Assert.That(File.Exists(DebianIcon(UserData)), Is.False);
            Assert.That(File.Exists(SystemFile), Is.True);
        });
    }

    [Test]
    public void Deb_dark_keeps_the_icon_of_an_override_it_could_not_remove()
    {
        LinuxAppIconIntegration integration = Debian();
        integration.Apply(AppIconVariant.Light);
        string applications = Path.GetDirectoryName(Override(UserData))!;

        // Windows refuses to delete a file open without FileShare.Delete; elsewhere a folder without write
        // permission refuses it, except to root.
        FileStream? held = OperatingSystem.IsWindows()
            ? new FileStream(Override(UserData), FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(applications, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            integration.Apply(AppIconVariant.Dark);
        }
        finally
        {
            held?.Dispose();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    applications,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
        }

        Assume.That(File.Exists(Override(UserData)), "The override's removal was not refused.");
        Assert.That(File.ReadAllBytes(DebianIcon(UserData)), Is.EqualTo(s_light));
    }

    [Test]
    public void Deb_leaves_an_override_of_the_users_alone()
    {
        LinuxAppIconIntegration integration = Debian();
        string theirs = SystemDesktopFile.Replace("beutl_icon.png", "my_icon.png");
        Directory.CreateDirectory(Path.GetDirectoryName(Override(UserData))!);
        File.WriteAllText(Override(UserData), theirs);

        integration.Apply(AppIconVariant.Light);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Override(UserData)), Is.EqualTo(theirs), "Light");
            Assert.That(File.Exists(DebianIcon(UserData)), Is.False, "Light writes no icon that nothing names.");
        });

        integration.Apply(AppIconVariant.Dark);
        Assert.That(File.ReadAllText(Override(UserData)), Is.EqualTo(theirs), "Dark");
    }

    // AppIconService applies at every start, so an unchanged choice must leave every file and its time alone.
    [TestCase("Flatpak")]
    [TestCase("deb")]
    public void A_second_apply_writes_nothing(string launcher)
    {
        LinuxAppIconIntegration integration = launcher == "Flatpak" ? Flatpak() : Debian();
        Directory.CreateDirectory(UserData);

        foreach (AppIconVariant icon in (AppIconVariant[])[AppIconVariant.Light, AppIconVariant.Dark])
        {
            integration.Apply(icon);
            Dictionary<string, DateTime> before = Backdate(UserData);

            integration.Apply(icon);

            Assert.That(Times(UserData), Is.EqualTo(before), icon.ToString());
        }
    }

    // The deb's files are on disk, but a zip or a build of the sources runs: it has no launcher to change.
    [TestCase("zip", "/home/user/Beutl/Beutl", true, false, null)]
    [TestCase("source build", "/home/user/beutl/bin/Debug/net11.0/Beutl", true, false, null)]
    [TestCase("deb program without the deb's desktop file", LinuxAppIconIntegration.DebianProgram, false, false, null)]
    [TestCase("FLATPAK_ID outside a sandbox", "/home/user/Beutl/Beutl", false, false, "net.beditor.Beutl")]
    [TestCase("another Flatpak's sandbox", "/app/lib/beutl/Beutl", false, true, "org.example.Other")]
    public void Other_layouts_do_nothing(
        string _,
        string processPath,
        bool debInstalled,
        bool sandbox,
        string? flatpakId
    )
    {
        if (debInstalled)
            WriteSystemFile();

        if (sandbox)
            File.WriteAllText(Path.Combine(_root, ".flatpak-info"), "[Application]\nname=org.example.Other\n");

        var integration = new LinuxAppIconIntegration(
            _root,
            Variables(("HOME", _home), ("FLATPAK_ID", flatpakId)),
            processPath,
            () => throw new AssertionException("Nothing reads the light icon.")
        );

        integration.Apply(AppIconVariant.Light);
        integration.Apply(AppIconVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(integration.Launcher, Is.EqualTo(LinuxAppLauncher.None));
            Assert.That(Directory.EnumerateFileSystemEntries(_home), Is.Empty);
        });
    }

    [Test]
    public void An_unreadable_light_icon_leaves_the_launcher_alone()
    {
        File.WriteAllText(Path.Combine(_root, ".flatpak-info"), "[Application]\nname=net.beditor.Beutl\n");
        var integration = new LinuxAppIconIntegration(
            _root,
            Variables(("HOME", _home), ("FLATPAK_ID", "net.beditor.Beutl")),
            "/app/lib/beutl/Beutl",
            () => throw new FileNotFoundException("The light icon is not in this build.")
        );

        integration.Apply(AppIconVariant.Light);

        Assert.Multiple(() =>
        {
            Assert.That(integration.Launcher, Is.EqualTo(LinuxAppLauncher.None));
            Assert.That(Directory.EnumerateFileSystemEntries(_home), Is.Empty);
        });
    }

    [AvaloniaTest]
    public void The_light_icon_is_the_256_px_light_tile()
    {
        using var stream = new MemoryStream(LinuxAppIconIntegration.LoadLightIcon());
        using var bitmap = new Bitmap(stream);
        Assert.That(bitmap.PixelSize, Is.EqualTo(new PixelSize(256, 256)));
    }

    private string SandboxData => Path.Combine(_home, ".var", "app", "net.beditor.Beutl", "data");

    private LinuxAppIconIntegration Flatpak(string? hostXdgDataHome = null)
    {
        File.WriteAllText(Path.Combine(_root, ".flatpak-info"), "[Application]\nname=net.beditor.Beutl\n");
        return new LinuxAppIconIntegration(
            _root,
            Variables(
                ("HOME", _home),
                ("FLATPAK_ID", "net.beditor.Beutl"),
                ("XDG_DATA_HOME", SandboxData),
                ("HOST_XDG_DATA_HOME", hostXdgDataHome)
            ),
            "/app/lib/beutl/Beutl",
            () => s_light
        );
    }

    private LinuxAppIconIntegration Debian(string? xdgDataHome = null)
    {
        WriteSystemFile();
        return new LinuxAppIconIntegration(
            _root,
            Variables(("HOME", _home), ("XDG_DATA_HOME", xdgDataHome)),
            LinuxAppIconIntegration.DebianProgram,
            () => s_light
        );
    }

    private void WriteSystemFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SystemFile)!);
        File.WriteAllText(SystemFile, SystemDesktopFile);
    }

    private static Func<string, string?> Variables(params (string Name, string? Value)[] variables) =>
        name => variables.FirstOrDefault(variable => variable.Name == name).Value;

    // Sets every file and directory under root to an old time and gives back the times.
    private static Dictionary<string, DateTime> Backdate(string root)
    {
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, s_old);

        // Deepest first, as setting a directory's time does not move its parent's.
        foreach (
            string directory in Directory
                .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length)
        )
            Directory.SetLastWriteTimeUtc(directory, s_old);

        Directory.SetLastWriteTimeUtc(root, s_old);
        return Times(root);
    }

    private static Dictionary<string, DateTime> Times(string root) =>
        Directory
            .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Append(root)
            .ToDictionary(
                path => path,
                path => Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path)
            );
}
