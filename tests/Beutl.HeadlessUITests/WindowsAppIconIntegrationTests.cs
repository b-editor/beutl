using System.Runtime.Versioning;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// The Windows shortcuts that follow the app icon (#5456). The shortcuts are made in a temporary folder with the shell's
// own ShellLink object, so the Start menu, desktop and taskbar of the machine that runs the tests stay as they are.
[TestFixture, Platform("Win"), SupportedOSPlatform("windows")]
public sealed class WindowsAppIconIntegrationTests
{
    // An old write time, so that a rewrite shows however quickly the test runs.
    private static readonly DateTime s_backdated = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _root = null!;
    private string _exe = null!;
    private string _lightIcon = null!;
    private string _programs = null!;
    private string _desktop = null!;
    private string _pinned = null!;
    private int _notifications;

    [SetUp]
    public void CreateFolders()
    {
        _root = Directory.CreateTempSubdirectory("beutl-app-icon-").FullName;
        _exe = CreateFile("App", "Beutl.exe");
        _lightIcon = CreateFile("App", "AppIcons", "logo-light.ico");
        _programs = Directory.CreateDirectory(Path.Combine(_root, "Programs")).FullName;
        _desktop = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
        _pinned = Directory.CreateDirectory(Path.Combine(_root, "TaskBar")).FullName;
        _notifications = 0;
    }

    [TearDown]
    public void DeleteFolders() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Light_points_the_shortcuts_at_the_light_icon()
    {
        string[] shortcuts =
        [
            CreateShortcut(_programs, _exe),
            CreateShortcut(_desktop, _exe),
            CreateShortcut(_pinned, _exe),
        ];

        // On the thread pool, as AppIconService runs it.
        Task.Run(() => CreateIntegration().Apply(AppIconVariant.Light)).GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            foreach (string shortcut in shortcuts)
                Assert.That(IconOf(shortcut), Is.EqualTo((_lightIcon, 0)), shortcut);

            Assert.That(_notifications, Is.EqualTo(1));
        });
    }

    [Test]
    public void Dark_gives_the_shortcut_the_exe_icon_back()
    {
        string shortcut = CreateShortcut(_pinned, _exe);
        CreateIntegration().Apply(AppIconVariant.Light);

        CreateIntegration().Apply(AppIconVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(IconOf(shortcut), Is.EqualTo((string.Empty, 0)));
            Assert.That(_notifications, Is.EqualTo(2));
        });
    }

    // Dark is the default, so every start applies it. An icon that the user gave the shortcut stays.
    [Test]
    public void Dark_leaves_an_icon_that_the_user_chose()
    {
        string customIcon = CreateFile("Custom", "custom.ico");
        string shortcut = CreateShortcut(_desktop, _exe, customIcon, 3);
        File.SetLastWriteTimeUtc(shortcut, s_backdated);

        CreateIntegration().Apply(AppIconVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(IconOf(shortcut), Is.EqualTo((customIcon, 3)));
            Assert.That(File.GetLastWriteTimeUtc(shortcut), Is.EqualTo(s_backdated));
            Assert.That(_notifications, Is.Zero);
        });
    }

    // Light changes only the exe's own icon, so Dark never has to guess what an icon was before.
    [Test]
    public void Light_leaves_an_icon_that_the_user_chose()
    {
        string customIcon = CreateFile("Custom", "custom.ico");
        string shortcut = CreateShortcut(_desktop, _exe, customIcon, 3);
        File.SetLastWriteTimeUtc(shortcut, s_backdated);

        CreateIntegration().Apply(AppIconVariant.Light);

        Assert.Multiple(() =>
        {
            Assert.That(IconOf(shortcut), Is.EqualTo((customIcon, 3)));
            Assert.That(File.GetLastWriteTimeUtc(shortcut), Is.EqualTo(s_backdated));
            Assert.That(_notifications, Is.Zero);
        });
    }

    // A shortcut can name the exe itself for its icon, which is the same icon as none.
    [Test]
    public void Light_replaces_the_exe_icon_named_by_path()
    {
        string shortcut = CreateShortcut(_pinned, _exe, _exe, 0);

        CreateIntegration().Apply(AppIconVariant.Light);

        Assert.That(IconOf(shortcut), Is.EqualTo((_lightIcon, 0)));
    }

    [Test]
    public void A_shortcut_to_another_program_is_left_alone()
    {
        string shortcut = CreateShortcut(_pinned, CreateFile("Other", "Other.exe"));
        File.SetLastWriteTimeUtc(shortcut, s_backdated);

        CreateIntegration().Apply(AppIconVariant.Light);

        Assert.Multiple(() =>
        {
            Assert.That(IconOf(shortcut), Is.EqualTo((string.Empty, 0)));
            Assert.That(File.GetLastWriteTimeUtc(shortcut), Is.EqualTo(s_backdated));
            Assert.That(_notifications, Is.Zero);
        });
    }

    // Each start applies the icon again, and a shortcut that already shows it is not rewritten.
    [Test]
    public void Applying_the_same_icon_again_writes_nothing()
    {
        string shortcut = CreateShortcut(_pinned, _exe);
        CreateIntegration().Apply(AppIconVariant.Light);
        File.SetLastWriteTimeUtc(shortcut, s_backdated);

        CreateIntegration().Apply(AppIconVariant.Light);

        Assert.Multiple(() =>
        {
            Assert.That(File.GetLastWriteTimeUtc(shortcut), Is.EqualTo(s_backdated));
            Assert.That(_notifications, Is.EqualTo(1));
        });
    }

    // The installer puts its shortcut at the top of Programs, but a user can move it into a folder.
    [Test]
    public void A_shortcut_in_a_subfolder_of_the_Start_menu_is_found()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_programs, "Video")).FullName;
        string shortcut = CreateShortcut(folder, _exe);

        CreateIntegration().Apply(AppIconVariant.Light);

        Assert.That(IconOf(shortcut), Is.EqualTo((_lightIcon, 0)));
    }

    private WindowsAppIconIntegration CreateIntegration() =>
        new(
            _exe,
            _lightIcon,
            [
                new(_programs, IncludeSubfolders: true),
                new(_desktop, IncludeSubfolders: false),
                new(_pinned, IncludeSubfolders: false),
            ],
            () => _notifications++
        );

    private string CreateFile(params string[] parts)
    {
        string path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static string CreateShortcut(string folder, string target, string iconPath = "", int iconIndex = 0)
    {
        string path = Path.Combine(folder, Path.GetFileNameWithoutExtension(target) + ".lnk");
        using WindowsShellLink link = WindowsShellLink.Create();
        link.SetTargetPath(target);
        if (iconPath.Length != 0)
            link.SetIconLocation(iconPath, iconIndex);

        link.Save(path);
        return path;
    }

    private static (string Path, int Index) IconOf(string shortcut)
    {
        using WindowsShellLink link = WindowsShellLink.Load(shortcut);
        return link.GetIconLocation();
    }
}
