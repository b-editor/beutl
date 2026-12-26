using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;
using FFmpegStrings = Beutl.Extensions.FFmpeg.Properties.Strings;

namespace Beutl.UnitTests.Extensions.FFmpeg;

// The installation of the builds for Windows and Linux. A folder with a file "version.txt" stands for libraries that can be loaded.
[TestFixture]
[NonParallelizable]
public sealed class FFmpegComponentTests
{
    private static readonly Regex s_builds = new(@"^ffmpeg-n8.*-gpl-shared-8.*\.zip$");

    private readonly List<RuntimeComponentManager> _managers = [];
    private string _home = null!;
    private CancellationTokenSource _timeout = null!;

    private string Installed => Path.Combine(_home, "ffmpeg");

    [SetUp]
    public void SetUp()
    {
        FFmpegLibraryState.MarkInstalled();
        _home = Directory.CreateTempSubdirectory("beutl-ffmpeg-").FullName;
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    }

    [TearDown]
    public void TearDown()
    {
        foreach (RuntimeComponentManager manager in _managers)
            manager.Dispose();
        _managers.Clear();
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
        FFmpegLibraryState.MarkInstalled();
    }

    [Test]
    public async Task The_program_and_the_libraries_are_put_in_one_folder()
    {
        RuntimeComponentInstaller installer = Installer(
            Archive("8.1.4", ("bin/ffmpeg.exe", "a program"), ("lib/avcodec.lib", "a library"), ("LICENSE.txt", ""))
        );

        RuntimeComponentResult result = await installer.EnsureInstalledAsync(_timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
            Assert.That(
                Directory.GetFiles(Installed).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "version.txt", "ffmpeg.exe", "avcodec.lib" })
            );
            Assert.That(
                await installer.Component.FindInstalledAsync(_timeout.Token),
                Is.EqualTo(new RuntimeComponentInfo("8.1.4", Installed))
            );
            Assert.That(
                Directory.GetDirectories(_home),
                Is.EqualTo(new[] { Installed }),
                "Nothing of the download stays."
            );
            Assert.That(FFmpegLibraryState.IsLibrariesMissing, Is.False);
        }
    }

    [Test]
    public async Task An_update_replaces_the_files_and_not_only_adds_to_them()
    {
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "version.txt"), "8.0");
        File.WriteAllText(Path.Combine(Installed, "avcodec-old.dll"), "");
        RuntimeComponentInstaller installer = Installer(Archive("8.1.4"));

        await installer.InstallAsync(reinstall: true, _timeout.Token);

        Assert.That(Directory.GetFiles(Installed).Select(Path.GetFileName), Is.EqualTo(new[] { "version.txt" }));
        Assert.That((await installer.Component.FindInstalledAsync(_timeout.Token))?.Version, Is.EqualTo("8.1.4"));
    }

    [Test]
    public async Task One_that_cannot_be_loaded_any_more_is_replaced()
    {
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "avcodec-62.dll"), "Damaged.");
        RuntimeComponentInstaller installer = Installer(Archive("8.1.4"));

        RuntimeComponentResult result = await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        Assert.That(Directory.GetFiles(Installed).Select(Path.GetFileName), Is.EqualTo(new[] { "version.txt" }));
    }

    // Two that start at the same time without FFmpeg both download it. The second would take the files away from under the first.
    [Test]
    public async Task One_that_another_Beutl_has_installed_meanwhile_is_used()
    {
        RuntimeComponentInstaller installer = Installer(Archive("8.1.4"), serving: () =>
        {
            Directory.CreateDirectory(Installed);
            File.WriteAllText(Path.Combine(Installed, "version.txt"), "8.1.3");
        });

        await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That((await installer.Component.FindInstalledAsync(_timeout.Token))?.Version, Is.EqualTo("8.1.3"));
        Assert.That(FFmpegLibraryState.IsLibrariesMissing, Is.False);
    }

    [Test]
    public async Task A_build_that_cannot_be_loaded_leaves_the_one_before()
    {
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "version.txt"), "8.0");
        RuntimeComponentInstaller installer = Installer(Archive(version: null, ("bin/ffmpeg.exe", "")));

        RuntimeComponentResult result = await installer.InstallAsync(reinstall: true, _timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failure?.Message, Is.EqualTo(FFmpegStrings.FFmpeg_verification_failed));
            Assert.That((await installer.Component.FindInstalledAsync(_timeout.Token))?.Version, Is.EqualTo("8.0"));
            Assert.That(
                FFmpegLibraryState.IsLibrariesMissing,
                Is.False,
                "Those who wait for FFmpeg can go on with the one before."
            );
        }
    }

    [Test]
    public async Task A_first_build_that_cannot_be_loaded_is_removed_again()
    {
        RuntimeComponentInstaller installer = Installer(Archive(version: null, ("bin/ffmpeg.exe", "")));

        await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That(Directory.Exists(Installed), Is.False);
        Assert.That(
            (FFmpegLibraryState.IsLibrariesMissing, FFmpegLibraryState.IsVerificationInProgress),
            Is.EqualTo((true, false))
        );
    }

    [Test]
    public async Task A_damaged_archive_is_not_unpacked()
    {
        byte[] archive = Archive("8.1.4");
        RuntimeComponentInstaller installer = Installer(archive, served: [.. archive[..^1], (byte)~archive[^1]]);

        RuntimeComponentResult result = await installer.EnsureInstalledAsync(_timeout.Token);

        Assert.That(result.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
        Assert.That(Directory.Exists(Installed), Is.False);
    }

    // Proxies are not generated while a new one is tried out.
    [Test]
    public async Task An_update_that_cannot_be_downloaded_leaves_the_one_before_in_use()
    {
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "version.txt"), "8.0");
        byte[] archive = Archive("8.1.4");
        RuntimeComponentInstaller installer = Installer(archive, served: [.. archive[..^1], (byte)~archive[^1]]);

        RuntimeComponentResult result = await installer.InstallAsync(reinstall: true, _timeout.Token);

        Assert.That(result.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
        Assert.That(
            (FFmpegLibraryState.IsLibrariesMissing, FFmpegLibraryState.IsVerificationInProgress),
            Is.EqualTo((false, false))
        );
    }

    [Test]
    public async Task An_uninstalled_one_is_told_as_missing()
    {
        RuntimeComponentInstaller installer = Installer(Archive("8.1.4"));
        await installer.EnsureInstalledAsync(_timeout.Token);

        await installer.UninstallAsync(_timeout.Token);

        Assert.That(Directory.Exists(Installed), Is.False);
        Assert.That(FFmpegLibraryState.IsLibrariesMissing, Is.True);
    }

    [Test]
    public async Task Only_a_newer_version_is_an_update()
    {
        FFmpegComponent component = Component();
        using var client = new HttpClient(new FakeServer(_ => Releases([])));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                await component.FindReleaseAsync(null, client, _timeout.Token),
                Is.EqualTo(new RuntimeComponentRelease("8.1.4", 0))
            );
            Assert.That(
                (await component.FindReleaseAsync(new("8.1.3", Installed), client, _timeout.Token))?.IsUpdate,
                Is.True
            );
            Assert.That(
                (await component.FindReleaseAsync(new("8.1.4", Installed), client, _timeout.Token))?.IsUpdate,
                Is.False
            );
            Assert.That(
                (await component.FindReleaseAsync(new("8.2", Installed), client, _timeout.Token))?.IsUpdate,
                Is.False
            );
            Assert.That(
                await component.FindReleaseAsync(
                    new("8.0", "/usr/lib", RuntimeComponentOrigin.External),
                    client,
                    _timeout.Token
                ),
                Is.Null,
                "Who installed that one updates it."
            );
        }
    }

    [Test]
    public void The_folder_tells_who_installed_it()
    {
        FFmpegComponent component = Component();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                component.Describe("n8.1.4-45-gf8dfad3613", Installed),
                Is.EqualTo(new RuntimeComponentInfo("8.1.4", Installed))
            );
            Assert.That(
                component.Describe("8.1.3", Path.Combine(AppContext.BaseDirectory, "FFmpegWorker")),
                Is.EqualTo(new RuntimeComponentInfo("8.1.3", null, RuntimeComponentOrigin.Bundled))
            );
            Assert.That(
                component.Describe("N-120000-g0123456789", Path.Combine(_home, "ffmpeg-other")),
                Is.EqualTo(
                    new RuntimeComponentInfo(null, Path.Combine(_home, "ffmpeg-other"), RuntimeComponentOrigin.External)
                )
            );
        }
    }

    [Test]
    public async Task The_archives_that_earlier_versions_kept_are_deleted()
    {
        string downloads = Directory.CreateDirectory(Path.Combine(_home, "tmp")).FullName;
        string archive = Path.Combine(downloads, "ffmpeg-n8.0-latest-win64-gpl-shared-8.0.zip");
        string other = Path.Combine(downloads, "other.zip");
        File.WriteAllText(archive, "");
        File.WriteAllText(other, "");

        await Component().CleanUpAsync(_timeout.Token);

        Assert.That(Directory.GetFiles(downloads), Is.EqualTo(new[] { other }));
    }

    private FFmpegComponent Component() => new(_home, s_builds, (_, _) =>
        {
            string version = Path.Combine(Installed, "version.txt");
            return File.Exists(version)
                ? Task.FromResult<(string?, string?)>(("n" + File.ReadAllText(version), Installed))
                : throw new FFmpegLibrariesNotFoundException("There is no FFmpeg.");
        });

    private RuntimeComponentInstaller Installer(byte[] archive, byte[]? served = null, Action? serving = null)
    {
        var server = new FakeServer(request =>
        {
            if (request.RequestUri!.AbsoluteUri == FFmpegBuilds.ReleasesUrl)
                return Releases(archive);
            serving?.Invoke();
            return FakeServer.Ok(served ?? archive);
        });
        var manager = new RuntimeComponentManager(_home, () => server);
        _managers.Add(manager);
        return manager.Register(Component());
    }

    private static HttpResponseMessage Releases(byte[] archive) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""
                [{"assets":[{"name":"ffmpeg-n8.1.4-45-gf8dfad3613-win64-gpl-shared-8.1.zip","size":{{archive.Length}},
                "digest":"sha256:{{Convert.ToHexStringLower(
                    SHA256.HashData(archive)
                )}}","browser_download_url":"https://github.com/file.zip"}]}]
                """,
                Encoding.UTF8,
                "application/json"
            ),
        };

    private static byte[] Archive(string? version, params (string Name, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (
                (string name, string content) in version is null ? files : [("bin/version.txt", version), .. files]
            )
            {
                using var writer = new StreamWriter(
                    zip.CreateEntry("ffmpeg-n8.1.4-45-gf8dfad3613-win64-gpl-shared-8.1/" + name).Open()
                );
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }
}
