extern alias CefWorker;

using System.Diagnostics;
using CefWorker::Beutl.CefWorker.Hosting;
using CefWorker::Beutl.CefWorker.Interop;

namespace Beutl.Html.Tests;

/// <summary>
/// Where the browser keeps its profile (#5823). Chromium writes its databases and caches there with many writes that wait for the
/// disk, so a profile on a slow or busy volume, which a <c>TMPDIR</c> on an external disk puts it on, holds every page back.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CefProfileLocationTests
{
    private const string SystemTemporary = "/var/folders/ab/cdefghijklmnopqrstuvwxyz0123456/T/";
    private const string External = "/Volumes/Drive/t/";

    [Test]
    public void Only_a_profile_whose_worker_let_go_of_its_marker_is_reaped()
    {
        string root = MakeFolder();
        try
        {
            string live = CefHost.CreateProfileDirectory([root]);
            using FileStream lease = CefHost.ClaimProfile(live);
            string other = CefHost.CreateProfileDirectory([root]);
            string stale = CefHost.CreateProfileDirectory([root]);
            CefHost.ClaimProfile(stale).Dispose();
            Directory.CreateDirectory(Path.Combine(stale, "Default", "Cache"));

            CefHost.CreateProfileDirectory([root]);

            Assert.That(Directory.Exists(stale), Is.False);
            Assert.That(Directory.Exists(live), Is.True);
            Assert.That(Directory.Exists(other), Is.True);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void A_profile_that_could_not_be_emptied_is_reaped_once_it_can_be()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            Assert.Ignore("Nothing keeps the root user from removing a file.");
        }

        string root = MakeFolder();
        try
        {
            string profile = CefHost.CreateProfileDirectory([root]);
            CefHost.ClaimProfile(profile).Dispose();
            string cache = Path.Combine(profile, "Default", "Cache");
            Directory.CreateDirectory(cache);
            string state = Path.Combine(profile, "Local State");
            File.WriteAllText(state, "{}");
            using (var held = new HeldFile(profile))
            {
                Assert.Throws<IOException>(() => CefHost.RemoveProfile(profile));
                Assert.That(Directory.Exists(cache), Is.False, "What can be removed is removed at once.");
                Assert.That(File.Exists(state), Is.False, "What can be removed is removed at once.");
                Assert.That(File.Exists(held.FilePath), Is.True);
            }

            CefHost.CreateProfileDirectory([root]);

            Assert.That(Directory.Exists(profile), Is.False);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A file in the profile that cannot be removed until this is disposed: on Windows it is open, and elsewhere, where an open
    // file can be removed, it is in a folder that cannot be written to.
    private sealed class HeldFile : IDisposable
    {
        private readonly string _folder;
        private readonly FileStream _stream;

        public HeldFile(string profile)
        {
            _folder = Path.Combine(profile, "Held");
            Directory.CreateDirectory(_folder);
            FilePath = Path.Combine(_folder, "file");
            _stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }

        public string FilePath { get; }

        public void Dispose()
        {
            _stream.Dispose();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Test]
    public void A_profile_without_a_marker_is_reaped_only_when_it_is_old()
    {
        string root = MakeFolder();
        try
        {
            string old = CefHost.CreateProfileDirectory([root]);
            string recent = CefHost.CreateProfileDirectory([root]);
            Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
            Directory.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-6));

            CefHost.CreateProfileDirectory([root]);

            Assert.That(Directory.Exists(old), Is.False);
            Assert.That(Directory.Exists(recent), Is.True);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Disposing_the_host_lets_the_worker_exit_cleanly_and_remove_its_profile()
    {
        CefTestEnvironment.RequireRenderer();
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("TMPDIR does not move the temporary folder on Windows.");
        }

        string folder = MakeFolder();
        string? profile = null;
        try
        {
            using var scope = new TemporaryFolderScope(folder);
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);
            await using (HtmlPage page = await client.OpenPageAsync(new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder("seek-box"),
                Width = 640,
                Height = 360,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            }))
            {
                using HtmlPageFrame frame = await page.RenderAsync(0.5);
            }

            int pid = process.ProcessId;
            profile = OpenProfileDirectory(pid);
            Assert.That(profile, Is.Not.Null, "The worker's profile folder could not be found.");
            using Process worker = Process.GetProcessById(pid);
            process.Dispose();

            await worker.WaitForExitAsync().WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(process.ExitCode, Is.EqualTo(0), "The worker was killed instead of exiting cleanly.");
                Assert.That(Directory.Exists(profile), Is.False, "The profile folder was left behind.");
            });
        }
        finally
        {
            if (profile is not null && Directory.Exists(profile))
            {
                Directory.Delete(profile, recursive: true);
            }

            Directory.Delete(folder, recursive: true);
        }
    }

    // The profile folder this worker holds open, found by the marker file it keeps while the worker runs.
    private static string? OpenProfileDirectory(int pid)
    {
        const string marker = ".beutl-cef-profile";
        if (OperatingSystem.IsLinux())
        {
            string fds = $"/proc/{pid}/fd";
            if (!Directory.Exists(fds))
            {
                return null;
            }

            foreach (string fd in Directory.EnumerateFiles(fds))
            {
                try
                {
                    FileSystemInfo? target = File.ResolveLinkTarget(fd, returnFinalTarget: true);
                    if (target is not null && Path.GetFileName(target.FullName) == marker)
                    {
                        return Path.GetDirectoryName(target.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            var info = new ProcessStartInfo("/usr/sbin/lsof")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            info.ArgumentList.Add("-p");
            info.ArgumentList.Add(pid.ToString());
            info.ArgumentList.Add("-Fn");
            using Process? lsof = Process.Start(info);
            if (lsof is null)
            {
                return null;
            }

            string output = lsof.StandardOutput.ReadToEnd();
            lsof.WaitForExit(TestLimits.Hang);
            foreach (string line in output.Split('\n'))
            {
                if (line.StartsWith('n') && line.EndsWith("/" + marker, StringComparison.Ordinal))
                {
                    return Path.GetDirectoryName(line[1..]);
                }
            }
        }

        return null;
    }

    [Test]
    public void The_system_folder_for_temporary_files_comes_first_where_there_is_one()
        => Assert.That(CefHost.ProfileRoots(External, SystemTemporary), Is.EqualTo(new[] { SystemTemporary, External }));

    [Test]
    public void The_temporary_folder_alone_is_used_where_there_is_no_system_folder()
        => Assert.That(CefHost.ProfileRoots(External, null), Is.EqualTo(new[] { External }));

    [Test]
    public void A_folder_is_not_tried_twice_however_its_slash_is_written()
        => Assert.That(CefHost.ProfileRoots(SystemTemporary, SystemTemporary.TrimEnd('/')), Is.EqualTo(new[] { SystemTemporary }));

    [Test]
    public void A_folder_that_cannot_hold_it_leaves_the_next_to_try()
    {
        string scratch = MakeFolder();
        try
        {
            string notAFolder = Path.Combine(scratch, "file");
            File.WriteAllText(notAFolder, "x");
            string good = Path.Combine(scratch, "good");
            Directory.CreateDirectory(good);

            string profile = CefHost.CreateProfileDirectory([Path.Combine(notAFolder, "inside"), good]);

            Assert.That(Path.GetDirectoryName(profile), Is.EqualTo(good));
            Assert.That(Directory.Exists(profile), Is.True);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Test]
    public void Where_nothing_can_hold_it_the_error_says_where_it_tried()
    {
        string scratch = MakeFolder();
        try
        {
            string notAFolder = Path.Combine(scratch, "file");
            File.WriteAllText(notAFolder, "x");
            string first = Path.Combine(notAFolder, "one");
            string second = Path.Combine(notAFolder, "two");

            IOException? error = Assert.Throws<IOException>(() => CefHost.CreateProfileDirectory([first, second]));

            Assert.That(error!.Message, Does.Contain(first));
            Assert.That(error.Message, Does.Contain(second));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Test]
    public void On_macOS_the_system_folder_for_temporary_files_is_found()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("Only macOS has a folder of its own for the temporary files of a user.");
        }

        string? folder = DarwinPaths.GetUserTemporaryDirectory();

        Assert.That(folder, Is.Not.Null);
        Assert.That(Directory.Exists(folder), Is.True);
    }

    [Test]
    public void On_macOS_the_profile_is_not_made_on_the_volume_of_a_TMPDIR_that_is_on_another()
    {
        using ScratchVolume volume = ScratchVolume.RequireOne();
        string temporary = Path.Combine(volume.MountPoint, "t");
        Directory.CreateDirectory(temporary);
        string? previous = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", temporary);
        try
        {
            string profile = CefHost.CreateProfileDirectory();
            try
            {
                Assert.That(Directory.Exists(profile), Is.True);
                Assert.That(profile, Does.Not.StartWith(volume.MountPoint));
                Assert.That(DeviceOf(profile), Is.Not.EqualTo(DeviceOf(temporary)), "the profile is on the volume of TMPDIR");
            }
            finally
            {
                Directory.Delete(profile, recursive: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
        }
    }

    [Test]
    public async Task On_macOS_the_worker_draws_a_page_where_TMPDIR_is_on_another_volume()
    {
        CefTestEnvironment.RequireRenderer();
        using ScratchVolume volume = ScratchVolume.RequireOne();
        string temporary = Path.Combine(volume.MountPoint, "t");
        Directory.CreateDirectory(temporary);
        string root = CefTestEnvironment.Root!;
        string worker = HtmlWorkerProcess.ResolveWorkerExecutable(AppContext.BaseDirectory, File.Exists)!;

        // As the host starts it: through the link in the CEF folder, which is what lets the sandbox run. The worker's own self test
        // draws the page at a few times, with no pipe to the host, so that only its TMPDIR is what this test changes.
        Assert.That(HtmlWorkerProcess.TryLinkLauncher(root, worker, out string launcher), Is.True, "the renderer could not be linked");
        string output = Path.Combine(volume.MountPoint, "frames");
        var info = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)!,
        };
        info.ArgumentList.Add("--self-test");
        info.ArgumentList.Add(CefTestEnvironment.PageFolder("seek-box"));
        info.ArgumentList.Add("--cef-dir");
        info.ArgumentList.Add(root);
        info.Environment["TMPDIR"] = temporary;
        info.Environment["BEUTL_CEF_SELFTEST"] = $"w=320;h=180;times=0,0.5,1;out={output}";

        using Process process = Process.Start(info)!;
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        string log = await standardOutput;
        TestContext.Out.WriteLine(log);
        Assert.That(process.ExitCode, Is.EqualTo(0), await standardError);
        Assert.That(log, Does.Contain("t=1:"), "the page was not drawn at its last time");
        Assert.That(File.Exists(Path.Combine(output, "frame-0.5.png")), Is.True);
    }

    private static string MakeFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bt-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string DeviceOf(string path)
    {
        var info = new ProcessStartInfo("/usr/bin/stat") { RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("%d");
        info.ArgumentList.Add(path);
        using Process process = Process.Start(info)!;
        string device = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return device;
    }

    /// <summary>A disk image mounted as a volume of its own, in a short folder under /tmp, for a test that needs a second volume.</summary>
    private sealed class ScratchVolume : IDisposable
    {
        private readonly string _folder;
        private bool _attached;

        private ScratchVolume(string folder, string mountPoint)
        {
            _folder = folder;
            MountPoint = mountPoint;
        }

        public string MountPoint { get; }

        /// <summary>Makes the volume, or skips the test saying that this machine cannot make one.</summary>
        public static ScratchVolume RequireOne()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Assert.Ignore("A second volume is made with hdiutil, which only macOS has.");
            }

            string id = Guid.NewGuid().ToString("N")[..8];
            string folder = Path.Combine(MakeFolder(), "image");
            Directory.CreateDirectory(folder);
            // Short, because a pipe's socket is in the folder TMPDIR names, and macOS refuses a long path for one.
            string mount = "/tmp/btv-" + id;
            Directory.CreateDirectory(mount);
            var volume = new ScratchVolume(folder, mount);
            string image = Path.Combine(folder, "volume.sparseimage");
            if (Run("create", "-size", "64m", "-fs", "APFS", "-volname", "btl-scratch", "-type", "SPARSE", "-quiet", image) is not (0, _)
                || Run("attach", image, "-nobrowse", "-noverify", "-mountpoint", mount, "-quiet") is not (0, _))
            {
                volume.Dispose();
                Assert.Ignore("This machine cannot make a disk image to use as a second volume.");
            }

            volume._attached = true;
            return volume;
        }

        public void Dispose()
        {
            if (_attached)
            {
                Run("detach", MountPoint, "-force", "-quiet");
                _attached = false;
            }

            TryDelete(MountPoint);
            TryDelete(Path.GetDirectoryName(_folder)!);
        }

        private static void TryDelete(string folder)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left for the system to clean: it is only a folder of a test.
            }
        }

        private static (int ExitCode, string Output) Run(params string[] arguments)
        {
            var info = new ProcessStartInfo("/usr/bin/hdiutil")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            try
            {
                using Process process = Process.Start(info)!;
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
                {
                    process.Kill(entireProcessTree: true);
                    return (-1, "hdiutil did not finish in 60 seconds");
                }

                return (process.ExitCode, output.Result + error.Result);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return (-1, ex.Message);
            }
        }
    }
}
