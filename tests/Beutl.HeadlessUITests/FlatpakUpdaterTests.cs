using System.Net;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class FlatpakUpdaterTests
{
    private const string Ref = "net.beditor.Beutl/x86_64/master";
    private const string Url = "https://downloads.example.test/registered?token=opaque";
    private string _root = null!;

    [SetUp]
    public void SetUp() =>
        Directory.CreateDirectory(
            _root = Path.Combine(Path.GetTempPath(), "beutl update " + Guid.NewGuid().ToString("N"))
        );

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private static UpdateDialogViewModel ViewModel(
        FlatpakUpdater? updater = null,
        HttpClient? client = null,
        Func<string, CancellationToken, Task<int>>? prepareExtensions = null,
        string? sha256 = null
    ) =>
        new(
            new AppUpdateResponse
            {
                LatestVersion = "2.0.0",
                Url = null,
                DownloadUrl = Url,
                Sha256 = sha256,
                IsLatest = false,
                MustLatest = false,
            },
            TestShell.Configuration.UpdateConfig,
            true,
            updater,
            client,
            prepareExtensions: prepareExtensions
        );

    private FlatpakUpdater Updater(
        string scope = "user",
        Func<string[], CancellationToken, Task<string>>? run = null,
        Func<string, string?>? read = null,
        string arch = "x86_64",
        string branch = "master"
    ) =>
        new(
            $"""
            [Application]
            name=net.beditor.Beutl
            [Instance]
            arch={arch}
            branch={branch}
            instance-path={_root.Replace("\\", "\\\\").Replace(" ", "\\s")}
            app-path=/install/{scope}/app/net.beditor.Beutl/{arch}/{branch}/old/files
            """,
            run,
            read
        );

    [TestCase("user", "--user", "x86_64")]
    [TestCase("system", "--system", "x86_64")]
    [TestCase("external", "--installation=external", "x86_64")]
    [TestCase("user", "--user", "aarch64")]
    [TestCase("system", "--system", "aarch64")]
    public async Task InstallTargetsTheRunningCopy(string scope, string option, string arch)
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        string reference = $"net.beditor.Beutl/{arch}/master";
        // The other architecture's copy is listed first: only the running one may be updated.
        string other = arch == "x86_64" ? "net.beditor.Beutl/aarch64/master" : Ref;
        string[]? install = null;
        var updater = Updater(
            scope,
            (args, _) =>
            {
                if (args.Contains("install"))
                    install = args;
                if (args[1] == "info")
                    Assert.That(args[^1], Is.EqualTo(reference));
                return Task.FromResult(
                    args[1] switch
                    {
                        "list" =>
                            $"{other}\tuser\n{reference}\tuser\n{reference}\tsystem\n{reference}\tsystem (external)\n",
                        "info" =>
                            $"/install/{(args[2] == "--user" ? "user" : args[2] == "--system" ? "system" : "external")}/app/{reference}/new",
                        _ => "",
                    }
                );
            },
            _ => "app/" + reference,
            arch
        );
        string bundle = Path.Combine(updater.DownloadDirectory, "update.flatpak");
        await updater.InstallAsync(bundle, default);
        // Only a system installation asks for an administrator, through pkexec.
        string[] flatpak =
        [
            "flatpak",
            "install",
            option,
            "--bundle",
            "--or-update",
            "--noninteractive",
            "--assumeyes",
            bundle,
        ];
        string[] expected = scope == "user" ? flatpak : ["pkexec", .. flatpak];
        Assert.That(install, Is.EqualTo(expected));
        Assert.That(updater.DownloadDirectory, Does.StartWith(Path.Combine(_root, "cache")));
    }

    // pkexec's exit codes for a dismissed prompt and for authorization it could not get, and a failure of
    // flatpak itself, which keeps its own message.
    [TestCase(126, "Error executing command as another user: Request dismissed", true)]
    [TestCase(127, "Error executing command as another user: Not authorized", true)]
    [TestCase(1, "error: Failed to install bundle net.beditor.Beutl: No space left on device", false)]
    public async Task RefusedAuthenticationExplainsWhatToDoNext(int exitCode, string error, bool refused)
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        var updater = Updater(
            "system",
            (args, _) =>
                args[1] switch
                {
                    "list" => Task.FromResult($"{Ref}\tsystem\n"),
                    "info" => Task.FromResult($"/install/system/app/{Ref}/new"),
                    _ => Task.FromException<string>(new FlatpakUpdater.HostCommandException(error, exitCode)),
                },
            _ => "app/" + Ref
        );
        Exception e = (
            await Assert.CatchAsync(() =>
                updater.InstallAsync(Path.Combine(updater.DownloadDirectory, "update.flatpak"), default)
            )
        )!;
        Assert.That(
            e,
            refused ? Is.TypeOf<UnauthorizedAccessException>() : Is.TypeOf<FlatpakUpdater.HostCommandException>()
        );
        Assert.That(e.Message, Is.EqualTo(refused ? MessageStrings.FlatpakUpdateNeedsAdministrator : error));
    }

    [TestCase("x86_64", "app/org.example.Other/x86_64/master")]
    [TestCase("x86_64", "app/net.beditor.Beutl/aarch64/master")]
    [TestCase("x86_64", "app/net.beditor.Beutl/x86_64/stable")]
    [TestCase("x86_64", "runtime/net.beditor.Beutl/x86_64/master")]
    [TestCase("x86_64", null)]
    [TestCase("aarch64", "app/net.beditor.Beutl/x86_64/master")]
    public async Task WrongBundleNeverReachesTheHostInstaller(string arch, string? reference)
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Updater(
                    run: (_, _) => throw new AssertionException("The host must not be invoked."),
                    read: _ => reference,
                    arch: arch
                )
                .InstallAsync(Path.Combine(_root, "update.flatpak"), default)
        );
    }

    [TestCase("i386", "master")]
    [TestCase("arm", "master")]
    [TestCase("", "master")]
    [TestCase("aarch64", "stable")]
    public void InstallationWithoutPublishedBundlesIsRejected(string arch, string branch)
    {
        Assert.Throws<InvalidDataException>(() => Updater(arch: arch, branch: branch));
    }

    [AvaloniaTest]
    [TestCase("success")]
    [TestCase("unknown-length")]
    [TestCase("http-error")]
    [TestCase("truncated")]
    [TestCase("large-header")]
    [TestCase("large-stream")]
    [TestCase("cancel")]
    public async Task UsesTheExistingDownloaderAndRejectsInvalidTransfers(string state)
    {
        using var response = new HttpResponseMessage(
            state == "http-error" ? HttpStatusCode.NotFound : HttpStatusCode.OK
        )
        {
            Content = state is "unknown-length" or "large-stream"
                ? new UnknownLengthContent()
                : new ByteArrayContent([1, 2, 3, 4]),
        };
        if (state == "truncated")
            response.Content.Headers.ContentLength = 5;
        if (state == "large-header")
            response.Content.Headers.ContentLength = FlatpakUpdater.MaximumBundleBytes + 1;
        using var client = new HttpClient(new Handler(response));
        var vm = ViewModel(client: client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "registered");
        if (state == "cancel")
            vm.Cancel();
        string? result = await vm.DownloadFile(cache, state == "large-stream" ? 3 : null);
        bool success = state is "success" or "unknown-length";
        Assert.That(result, success ? Is.EqualTo(path) : Is.Null);
        if (success)
        {
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(vm.ProgressValue.Value, Is.EqualTo(1));
        }
        if (state == "large-stream")
        {
            Assert.That(File.Exists(path), Is.False);
            Assert.That(Directory.GetFiles(_root, "*.part", SearchOption.AllDirectories), Is.Empty);
        }
    }

    [Test]
    public void NativeBundleMetadataReadsIdentityAndRejectsCorruption()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Uses the GLib library provided by Flatpak.");
        using var source = GetType()
            .Assembly.GetManifestResourceStream("Beutl.HeadlessUITests.Assets.Flatpak.beutl.flatpak")!;
        string path = Path.Combine(_root, "test.flatpak");
        using (var destination = File.Create(path))
            source.CopyTo(destination);
        Assert.That(FlatpakBundleMetadata.ReadRef(path), Is.EqualTo("app/" + Ref));
        File.WriteAllText(path, "app/" + Ref);
        Assert.That(FlatpakBundleMetadata.ReadRef(path), Is.Null);
    }

    [AvaloniaTest]
    [TestCase("complete", false)]
    [TestCase("cancel-ready", false)]
    [TestCase("cancel", true)]
    [TestCase("failure", false)]
    public async Task ActiveUpdateInstallsOrCancelsAndAlwaysRemovesTheBundle(string outcome, bool light)
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hostCalls = 0;
        var updater = Updater(
            run: async (args, token) =>
            {
                Interlocked.Increment(ref hostCalls);
                if (args[1] == "list")
                    return $"{Ref}\tuser\n";
                if (args[1] == "info")
                    return $"/install/user/app/{Ref}/new";
                Assert.That(await File.ReadAllBytesAsync(args[^1], token), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
                started.SetResult();
                await finish.Task.WaitAsync(token);
                if (outcome == "failure")
                    throw new IOException("install failed");
                return "";
            },
            read: _ => "app/" + Ref
        );
        using var client = new HttpClient(
            new Handler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) })
        );
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        int preparations = 0;
        var vm = ViewModel(updater, client, (_, _) => Task.FromResult(++preparations));
        var controller = new AppUpdateController(_ => vm, TestShell.Notifications, downloadsAutomatically: () => true);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var dialog = new UpdateDialog { DataContext = vm };
        var window = new Window
        {
            Width = 720,
            Height = 420,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        window.Show();
        Task closed = Task.CompletedTask;
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            Assert.That(await controller.TryStartAutomaticallyAsync(vm.Update), Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(n => n.Title == MessageStrings.UpdateReady_Title)
            );
            Notification ready = notifications.All.Last();
            Assert.That(ready.Message, Does.Contain(string.Format(MessageStrings.ExtensionUpdatesIncluded, 1)));
            Assert.That(
                ready.Actions!.Select(a => a.Text),
                Is.EqualTo(new[] { ExtensionsStrings.Install, MessageStrings.ReleaseNotes })
            );
            Assert.That(Bundles(), Has.Length.EqualTo(1));
            Assert.That(hostCalls, Is.Zero);
            closed = dialog.ShowAsync(window);
            HeadlessTestHelpers.Render();
            Assert.That(dialog.SecondaryButtonText, Is.EqualTo(MessageStrings.UpdateAction_Later));
            if (outcome == "complete")
            {
                Panel layout = dialog.GetVisualDescendants().OfType<Panel>().First(p => p.Name == "LayoutRoot");
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return layout.Opacity > 0.99;
                });
                HeadlessCapture.SaveIfRequested(dialog, nameof(FlatpakUpdaterTests), "ready");
                Button later = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SecondaryButton");
                HeadlessTestHelpers.Click(later);
                await closed.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(vm.Phase.Value, Is.EqualTo(AppUpdatePhase.Ready));
                Assert.That(hostCalls, Is.Zero);
                dialog = new UpdateDialog { DataContext = vm };
                closed = dialog.ShowAsync(window);
            }
            if (outcome == "cancel-ready")
            {
                dialog.Hide();
            }
            else
            {
                HeadlessTestHelpers.Render();
                Button install = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PrimaryButton");
                Assert.That(install.Content, Is.EqualTo(ExtensionsStrings.Install));
                HeadlessTestHelpers.Click(install);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(vm.Phase.Value, Is.EqualTo(AppUpdatePhase.Installing));
                if (outcome == "cancel")
                    dialog.Hide();
                else
                    finish.SetResult();
            }

            await vm.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(preparations, Is.EqualTo(1));
            HeadlessTestHelpers.Render();
            Assert.That(Bundles(), Is.Empty);
            Assert.That(
                vm.ProgressText.Value,
                Is.EqualTo(
                    outcome switch
                    {
                        "complete" => MessageStrings.FlatpakUpdateCompleted,
                        "cancel" or "cancel-ready" => MessageStrings.Canceled,
                        _ => "install failed",
                    }
                )
            );
            Assert.That(ready.CancellationToken.IsCancellationRequested, Is.True);
            Assert.That(dialog.IsPrimaryButtonEnabled, Is.False);
            Assert.That(window.IsVisible, Is.True);
        }
        finally
        {
            setting.Value = previous;
            vm.Cancel();
            finish.TrySetResult();
            if (vm.UpdateTask != null)
                await vm.UpdateTask;
            dialog.Hide();
            await closed;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AFailedUpdateCanBeRetriedFromTheDialog()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        int installs = 0;
        var updater = Updater(
            run: (args, _) =>
            {
                if (args[1] == "list")
                    return Task.FromResult($"{Ref}\tuser\n");
                if (args[1] == "info")
                    return Task.FromResult($"/install/user/app/{Ref}/new");
                return ++installs == 1 ? throw new IOException("install failed") : Task.FromResult("");
            },
            read: _ => "app/" + Ref
        );
        using var client = new HttpClient(new FreshResponseHandler());
        var vm = ViewModel(updater, client);

        vm.Start();
        await HeadlessTestHelpers.WaitUntilAsync(() => vm.Phase.Value == AppUpdatePhase.Ready);
        await vm.HandlePrimaryButtonClick();
        await vm.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(vm.ProgressText.Value, Is.EqualTo("install failed"));
            Assert.That(vm.IsRetryVisible.Value, Is.True);
            Assert.That(vm.CloseButtonText.Value, Is.EqualTo(Strings.Close));
        });

        vm.Retry();
        await vm.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(installs, Is.EqualTo(2));
            Assert.That(vm.ProgressText.Value, Is.EqualTo(MessageStrings.FlatpakUpdateCompleted));
            Assert.That(vm.IsRetryVisible.Value, Is.False);
        });
    }

    // A bundle still waiting for Install when Beutl quit is reused at the next start when it matches the update, and is
    // replaced otherwise; bundles that earlier versions left under new names in the cache are removed (#4944).
    [AvaloniaTest]
    [TestCase("same")]
    [TestCase("newer")]
    [TestCase("no digest")]
    public async Task ABundleLeftWhenBeutlQuitIsReusedOrReplacedWithoutASecondCopy(string update)
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Flatpak uses Unix paths.");
        byte[] bytes = [1, 2, 3, 4];
        string? installed = null;
        var updater = Updater(
            run: (args, _) =>
            {
                if (args[1] == "list")
                    return Task.FromResult($"{Ref}\tuser\n");
                if (args[1] == "info")
                    return Task.FromResult($"/install/user/app/{Ref}/new");
                installed = args[^1];
                Assert.That(File.ReadAllBytes(installed), Is.EqualTo(bytes));
                return Task.FromResult("");
            },
            read: _ => "app/" + Ref
        );
        string leftover = Path.Combine(_root, "cache", "beutl-update", "Beutl-2.0.0-x86_64.flatpak");
        string earlier = Path.Combine(_root, "cache", $"beutl-update-{Guid.NewGuid():N}.flatpak");
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        File.WriteAllBytes(leftover, update == "newer" ? [9, 9, 9, 9] : bytes);
        File.WriteAllBytes(earlier, bytes);
        var handler = new FreshResponseHandler();
        using var client = new HttpClient(handler);
        var vm = ViewModel(
            updater,
            client,
            sha256: update == "no digest" ? null : Convert.ToHexString(SHA256.HashData(bytes))
        );
        try
        {
            vm.Start();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Phase.Value == AppUpdatePhase.Ready);
            string[] waiting = Bundles();
            Assert.Multiple(() =>
            {
                Assert.That(handler.Requests, Is.EqualTo(update == "same" ? 0 : 1));
                Assert.That(waiting, Has.Length.EqualTo(1), "No second bundle appears.");
                Assert.That(waiting, update == "same" ? Does.Contain(leftover) : Does.Not.Contain(leftover));
            });

            await vm.HandlePrimaryButtonClick();
            await vm.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(vm.ProgressText.Value, Is.EqualTo(MessageStrings.FlatpakUpdateCompleted));
                Assert.That(installed, Is.EqualTo(waiting[0]));
                Assert.That(Bundles(), Is.Empty);
            });
        }
        finally
        {
            vm.Cancel();
            if (vm.UpdateTask != null)
                await vm.UpdateTask;
        }
    }

    // The files the update keeps under the instance path, apart from the download cache's lock.
    private string[] Bundles() =>
        [
            .. Directory
                .GetFiles(_root, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file) != ".lock"),
        ];

    [Test]
    public void EnvironmentWithoutMetadataRequiresManualUpdate()
    {
        if (File.Exists("/.flatpak-info"))
            Assert.Ignore("Requires a host outside the Flatpak sandbox.");
        string? previous = Environment.GetEnvironmentVariable("FLATPAK_ID");
        try
        {
            Environment.SetEnvironmentVariable("FLATPAK_ID", "net.beditor.Beutl");
            Assert.That(FlatpakUpdater.IsRunning, Is.False);
            Assert.That(FlatpakUpdater.RequiresManualUpdate, Is.True);
            Environment.SetEnvironmentVariable("FLATPAK_ID", null);
            Assert.That(FlatpakUpdater.RequiresManualUpdate, Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FLATPAK_ID", previous);
        }
    }

    [TestCase("ok")]
    [TestCase("fail")]
    [TestCase("wait")]
    public async Task HostProcessReportsErrorsAndStopsOnCancellation(string mode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Uses a POSIX test process.");
            return;
        }
        string script = Path.Combine(_root, "host");
        string pidFile = Path.Combine(_root, "pid");
        // flatpak-spawn's four options come first, then the host command.
        File.WriteAllText(
            script,
            "#!/bin/sh\ncase \"$5\" in\nok) printf '%s' \"$6\";;\nfail) echo denied >&2; exit 3;;\nwait) echo $$ > \"$6\"; touch \"$6.ready\"; exec sleep 30;;\nesac\n"
        );
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var cancellation = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(_root, "pid.ready") { EnableRaisingEvents = true };
        watcher.Created += (_, _) => ready.TrySetResult();
        Task<string> operation = FlatpakUpdater.RunHostAsync([mode, pidFile], cancellation.Token, script);
        try
        {
            if (mode == "ok")
                Assert.That(await operation, Is.EqualTo(pidFile));
            else if (mode == "fail")
            {
                var failure = (
                    await Assert.ThrowsAsync<FlatpakUpdater.HostCommandException>(async () => await operation)
                )!;
                Assert.That((failure.Message, failure.ExitCode), Is.EqualTo(("denied", 3)));
            }
            else
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                using var process = System.Diagnostics.Process.GetProcessById(
                    int.Parse(await File.ReadAllTextAsync(pidFile))
                );
                cancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () =>
                    await operation.WaitAsync(TimeSpan.FromSeconds(5))
                );
                Assert.That(process.HasExited, Is.True);
            }
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await operation;
            }
            catch (Exception) when (mode != "ok") { }
        }
    }

    private sealed class Handler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(Url));
            return Task.FromResult(response);
        }
    }

    // A response belongs to one download, so a retry needs its own.
    private sealed class FreshResponseHandler : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) }
            );
        }
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(new byte[] { 1, 2, 3, 4 }).AsTask();
    }
}
