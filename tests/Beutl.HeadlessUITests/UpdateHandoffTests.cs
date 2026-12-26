using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class UpdateHandoffTests
{
    private static readonly string[] s_command = ["bash", "-c", "echo update"];

    [AvaloniaTest]
    public async Task PrimaryButton_KeepsTheDialogOpenSoAFailedHandoffCanBeRead()
    {
        bool handled = false;
        var viewModel = new UpdateDialogViewModel(
            new AppUpdateResponse
            {
                LatestVersion = "2.0.0",
                Url = null,
                DownloadUrl = "https://downloads.example.test/update.zip",
                IsLatest = false,
                MustLatest = false,
            },
            new Beutl.Configuration.UpdateConfig(),
            false,
            loadMetadata: () =>
            {
                handled = true;
                return Task.FromResult<AssetMetadataJson?>(null);
            }
        );
        var dialog = new UpdateDialog { DataContext = viewModel };
        bool closing = false;
        dialog.Closing += (_, _) => closing = true;
        var window = new Window { Width = 400, Height = 400 };
        window.Show();
        Task closed = dialog.ShowAsync(window);
        try
        {
            HeadlessTestHelpers.Render();
            viewModel.IsPrimaryButtonEnabled.Value = true;
            HeadlessTestHelpers.Render();
            Button primary = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PrimaryButton");
            Assert.That(primary.IsVisible, Is.True);

            primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();

            Assert.That(handled, Is.True);
            Assert.That(closing, Is.False);
        }
        finally
        {
            dialog.Hide();
            await closed;
            window.Close();
        }
    }

    [Test]
    public void AFailureNamesTheStepAndAddsOnlyANewCause()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                UpdateDialogViewModel.DescribeFailure("Download failed.", new IOException("Disk full")),
                Is.EqualTo("Download failed.\nDisk full")
            );
            Assert.That(
                UpdateDialogViewModel.DescribeFailure("Download failed.", new InvalidDataException("Download failed.")),
                Is.EqualTo("Download failed.")
            );
        });
    }

    [Test]
    public void UnixZipStaging_StaysInTheHomeDirectory()
    {
        string staging = UpdateFolders.GetZipStagingDirectory("/mnt/apps/Beutl/", "/home/user/.beutl/tmp/update");

        Assert.That(staging, Is.EqualTo(Path.Combine("/home/user/.beutl/tmp/update", "Beutl")));
    }

    [Test]
    public void StagingInTheHomeDirectory_ReplacesAnExistingFolder()
    {
        string root = Directory.CreateTempSubdirectory("beutl-staging-").FullName;
        try
        {
            string staging = Directory.CreateDirectory(Path.Combine(root, "Beutl")).FullName;
            File.WriteAllText(Path.Combine(staging, "Beutl.dll"), "an update that was not installed");

            UpdateFolders.PrepareStagingDirectory(staging);

            Assert.That(Directory.GetFileSystemEntries(staging), Is.Empty);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void Terminal_IsFoundWithoutGnomeTerminal()
    {
        ProcessStartInfo? start = TerminalLauncher.CreateStartInfo(s_command, Installed("konsole", "xterm"), null);

        Assert.That(start, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(start!.FileName, Is.EqualTo("/usr/bin/konsole"));
            Assert.That(start.ArgumentList, Is.EqualTo(new[] { "-e", "bash", "-c", "echo update" }));
        });
    }

    [Test]
    public void Terminal_GnomeTerminalTakesTheCommandAfterDoubleDash()
    {
        ProcessStartInfo? start = TerminalLauncher.CreateStartInfo(s_command, Installed("gnome-terminal"), null);

        Assert.That(start?.FileName, Is.EqualTo("/usr/bin/gnome-terminal"));
        Assert.That(start!.ArgumentList, Is.EqualTo(new[] { "--", "bash", "-c", "echo update" }));
    }

    [Test]
    public void Terminal_DefaultTerminalLaunchersComeBeforeSpecificTerminals()
    {
        ProcessStartInfo? xdg = TerminalLauncher.CreateStartInfo(
            s_command,
            Installed("gnome-terminal", "x-terminal-emulator", "xdg-terminal-exec"),
            null
        );
        ProcessStartInfo? debian = TerminalLauncher.CreateStartInfo(
            s_command,
            Installed("gnome-terminal", "x-terminal-emulator"),
            null
        );

        Assert.Multiple(() =>
        {
            Assert.That(xdg?.FileName, Is.EqualTo("/usr/bin/xdg-terminal-exec"));
            Assert.That(xdg?.ArgumentList, Is.EqualTo(s_command));
            Assert.That(debian?.FileName, Is.EqualTo("/usr/bin/x-terminal-emulator"));
            Assert.That(debian?.ArgumentList, Is.EqualTo(new[] { "-e", "bash", "-c", "echo update" }));
        });
    }

    [Test]
    public void Terminal_TerminalVariableComesFirst()
    {
        ProcessStartInfo? known = TerminalLauncher.CreateStartInfo(
            s_command,
            Installed("x-terminal-emulator", "xfce4-terminal"),
            "xfce4-terminal"
        );
        // A terminal that is not listed gets the xterm convention.
        ProcessStartInfo? unknown = TerminalLauncher.CreateStartInfo(
            s_command,
            Installed("x-terminal-emulator", "st"),
            "st"
        );

        Assert.Multiple(() =>
        {
            Assert.That(known?.FileName, Is.EqualTo("/usr/bin/xfce4-terminal"));
            Assert.That(known?.ArgumentList, Is.EqualTo(new[] { "-x", "bash", "-c", "echo update" }));
            Assert.That(unknown?.FileName, Is.EqualTo("/usr/bin/st"));
            Assert.That(unknown?.ArgumentList, Is.EqualTo(new[] { "-e", "bash", "-c", "echo update" }));
        });
    }

    [Test]
    public void Terminal_MissingTerminalVariableFallsBackToTheOthers()
    {
        ProcessStartInfo? start = TerminalLauncher.CreateStartInfo(s_command, Installed("xterm"), "kitty");

        Assert.That(start?.FileName, Is.EqualTo("/usr/bin/xterm"));
    }

    [Test]
    public void Terminal_IsNullWhenNoneIsInstalled()
    {
        Assert.That(TerminalLauncher.CreateStartInfo(s_command, Installed(), null), Is.Null);
    }

    [Test]
    public void FindExecutable_SkipsFilesThatAreNotExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Uses Unix file modes.");
            return;
        }

        string root = Directory.CreateTempSubdirectory("beutl-terminal-").FullName;
        try
        {
            string first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            File.WriteAllText(Path.Combine(first, "xterm"), "");
            string executable = Path.Combine(second, "xterm");
            File.WriteAllText(executable, "");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string path = string.Join(':', Path.Combine(root, "missing"), first, second);

            Assert.Multiple(() =>
            {
                Assert.That(TerminalLauncher.FindExecutable("xterm", path), Is.EqualTo(executable));
                Assert.That(TerminalLauncher.FindExecutable("konsole", path), Is.Null);
                Assert.That(TerminalLauncher.FindExecutable(executable, null), Is.EqualTo(executable));
                Assert.That(TerminalLauncher.FindExecutable("xterm", null), Is.Null);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // A PATH lookup that finds only the given commands, in /usr/bin.
    private static Func<string, string?> Installed(params string[] commands)
    {
        return name => commands.Contains(name) ? "/usr/bin/" + name : null;
    }
}
