using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentBinaryLocatorTests
{
    // Started from the Dock, PATH lacks what only a shell's rc file adds, so the CLI is found where installers put it (#4941).
    [Test]
    public async Task FindsACliInAKnownLocationAndPutsItsDirectoryFirstOnItsPath()
    {
        var home = Directory.CreateTempSubdirectory("beutl-agent-home-");
        try
        {
            string command = $"beutl-test-agent-{Guid.NewGuid():N}";
            WriteExecutable(Path.Combine(home.FullName, ".nvm", "versions", "node", "v9.11.2", "bin"), command);
            string newest = WriteExecutable(Path.Combine(home.FullName, ".nvm", "versions", "node", "v20.11.1", "bin"), command);
            var locator = new AgentBinaryLocator(probeVersions: false)
            {
                HomeDirectory = home.FullName,
                ReadLoginPath = () => Task.FromResult<string?>(null),
            };
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = command };

            var nvm = await locator.ProbeAsync(provider);
            string local = WriteExecutable(Path.Combine(home.FullName, ".local", "bin"), command);
            var preferred = await locator.ProbeAsync(provider);

            Assert.Multiple(() =>
            {
                Assert.That(nvm.ExecutablePath, Is.EqualTo(newest));
                Assert.That(nvm.SearchPath!.Split(Path.PathSeparator)[0], Is.EqualTo(Path.GetDirectoryName(newest)));
                Assert.That(preferred.ExecutablePath, Is.EqualTo(local));
            });
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [Test]
    public void TheUsualPlacesAreSearchedWithoutAskingAShell()
    {
        var home = Directory.CreateTempSubdirectory("beutl-agent-home-");
        try
        {
            string command = $"beutl-test-agent-{Guid.NewGuid():N}";
            var locator = new AgentBinaryLocator
            {
                HomeDirectory = home.FullName,
                ReadLoginPath = () => throw new InvalidOperationException("A shell was asked."),
            };
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = command };

            bool before = locator.IsInUsualPlace(provider);
            WriteExecutable(Path.Combine(home.FullName, ".local", "bin"), command);

            Assert.Multiple(() =>
            {
                Assert.That(before, Is.False);
                Assert.That(locator.IsInUsualPlace(provider), Is.True);
                Assert.That(locator.IsInUsualPlace(provider with { Environment = new Dictionary<string, string> { ["PATH"] = home.FullName } }),
                    Is.False, "A PATH in the provider's settings is searched instead.");
            });
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // "Check again" reads the login shell's PATH again, so a CLI installed since it was read is found.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task CheckAgainReadsTheLoginPathAgain()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-login-");
        try
        {
            string command = $"beutl-test-agent-{Guid.NewGuid():N}";
            int reads = 0;
            var locator = new AgentBinaryLocator(probeVersions: false)
            {
                HomeDirectory = "",
                ReadLoginPath = () => Task.FromResult<string?>(++reads == 1 ? null : directory.FullName),
            };
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = command };

            var before = await locator.ProbeAsync(provider);
            string installed = WriteExecutable(directory.FullName, command);
            var cached = await locator.ProbeAsync(provider);
            locator.RefreshSearchPath();
            var after = await locator.ProbeAsync(provider);

            Assert.Multiple(() =>
            {
                Assert.That(before.ExecutablePath, Is.Null);
                Assert.That(cached.ExecutablePath, Is.Null, "the login PATH is read once until Check again");
                Assert.That(after.ExecutablePath, Is.EqualTo(installed));
                Assert.That(reads, Is.EqualTo(2));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // A version probe that failed for a runtime missing from the old PATH runs again after "Check again".
    [Test]
    [Platform(Exclude = "Win")]
    public async Task CheckAgainProbesTheVersionAgain()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-runtime-");
        try
        {
            string runtime = $"beutl-test-runtime-{Guid.NewGuid():N}";
            string runtimeDirectory = Path.Combine(directory.FullName, "runtime");
            WriteExecutable(runtimeDirectory, runtime, "#!/bin/sh\nprintf '%s\\n' '2.1.332 (Claude Code)'\n");
            string cli = WriteExecutable(Path.Combine(directory.FullName, "cli"), $"beutl-test-agent-{Guid.NewGuid():N}",
                $"#!/bin/sh\nexec {runtime} \"$@\"\n");
            int reads = 0;
            var locator = new AgentBinaryLocator
            {
                HomeDirectory = "",
                ReadLoginPath = () => Task.FromResult<string?>(++reads == 1 ? null : runtimeDirectory),
            };
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = cli };

            var before = await locator.ProbeAsync(provider);
            locator.RefreshSearchPath();
            var after = await locator.ProbeAsync(provider);

            Assert.Multiple(() =>
            {
                Assert.That(before.CliVersion, Is.Null);
                Assert.That(after.CliVersion, Is.EqualTo("2.1.332"));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestCase("/bin/bash", ".bashrc")]
    [TestCase("/bin/zsh", ".zshrc")]
    [Platform(Exclude = "Win")]
    public async Task FindsAnAgentOnlyOnTheInteractiveShellPath(string shell, string rcName)
    {
        if (!File.Exists(shell))
            Assert.Ignore($"{shell} is not installed.");
        var home = Directory.CreateTempSubdirectory("beutl-agent-shell-");
        try
        {
            string bin = Path.Combine(home.FullName, "custom agent bin");
            string command = $"beutl-test-agent-{Guid.NewGuid():N}";
            string executable = WriteExecutable(bin, command);
            File.WriteAllText(Path.Combine(home.FullName, rcName), """
                case $- in *i*) ;; *) return ;; esac
                [ "$BEUTL_AGENT_PATH_PROBE" = 1 ] || return
                printf '\036/path-from-a-banner\036\n'
                printf '%070000d' 0 >&2
                export PATH="$BEUTL_TEST_BIN:./relative-bin::$PATH"
                """);
            var locator = new AgentBinaryLocator(probeVersions: false)
            {
                HomeDirectory = home.FullName,
                ReadLoginPath = () => AgentBinaryLocator.ReadLoginPathAsync(shell, start =>
                {
                    start.Environment["HOME"] = home.FullName;
                    start.Environment["ZDOTDIR"] = home.FullName;
                    start.Environment["BEUTL_TEST_BIN"] = bin;
                }),
            };

            var result = await locator.ProbeAsync(AgentProviderDescriptor.ClaudeCode with { Command = command });
            Assert.Multiple(() =>
            {
                Assert.That(result.ExecutablePath, Is.EqualTo(executable));
                Assert.That(result.SearchPath!.Split(Path.PathSeparator), Does.Not.Contain("./relative-bin"));
                Assert.That(result.SearchPath!.Split(Path.PathSeparator), Does.Not.Contain("/path-from-a-banner"));
            });
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [TestCase("exit 17")]
    [TestCase("printf '%070000d' 0")]
    [TestCase("exec /bin/sleep 15")]
    [Platform(Exclude = "Win")]
    public async Task FallsBackToZshLoginPathWhenInteractiveDiscoveryFails(string startup)
    {
        const string shell = "/bin/zsh";
        if (!File.Exists(shell))
            Assert.Ignore($"{shell} is not installed.");
        var home = Directory.CreateTempSubdirectory("beutl-agent-shell-fallback-");
        try
        {
            File.WriteAllText(Path.Combine(home.FullName, ".zprofile"), "export PATH=/beutl-test-login:/usr/bin:/bin");
            File.WriteAllText(Path.Combine(home.FullName, ".zshrc"), "export PATH=/beutl-test-interactive:/usr/bin:/bin\n" + startup);

            string? path = await AgentBinaryLocator.ReadLoginPathAsync(shell, start =>
            {
                start.Environment["HOME"] = home.FullName;
                start.Environment["ZDOTDIR"] = home.FullName;
            }, TimeSpan.FromSeconds(1));

            Assert.That(path?.Split(Path.PathSeparator), Does.Contain("/beutl-test-login").And.Not.Contain("/beutl-test-interactive"));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [TestCase("export PATH=/beutl-test-interactive:$PATH", true)]
    [TestCase("exit 17", false)]
    [TestCase("exec /bin/sleep 15", false)]
    [Platform(Exclude = "Win")]
    public async Task BashPreservesLoginPathWithOrWithoutSuccessfulInteractiveStartup(string startup, bool interactive)
    {
        const string shell = "/bin/bash";
        if (!File.Exists(shell))
            Assert.Ignore($"{shell} is not installed.");
        using var home = new TemporaryShellHome();
        File.WriteAllText(Path.Combine(home.Path, ".bash_profile"), "export PATH=/beutl-test-login:/usr/bin:/bin");
        File.WriteAllText(Path.Combine(home.Path, ".bashrc"), startup);

        string? path = await AgentBinaryLocator.ReadLoginPathAsync(shell, start =>
            start.Environment["HOME"] = home.Path, TimeSpan.FromSeconds(1));

        Assert.That(path?.Split(Path.PathSeparator), Does.Contain("/beutl-test-login"));
        Assert.That(path!.Split(Path.PathSeparator).Contains("/beutl-test-interactive"), Is.EqualTo(interactive));
    }

    [TestCase("/bin/bash", ".bashrc")]
    [TestCase("/bin/zsh", ".zshrc")]
    [Platform(Exclude = "Win")]
    public async Task BackgroundStartupChildDoesNotBlockTheProbeOrOutliveIt(string shell, string rcName)
    {
        if (!File.Exists(shell) || !File.Exists("/bin/bash"))
            Assert.Ignore("The shell or probe supervisor is not installed.");
        using var home = new TemporaryShellHome();
        string marker = Path.Combine(home.Path, "late-write");
        File.WriteAllText(Path.Combine(home.Path, rcName), """
            ( /bin/sleep 2; printf leftover > "$BEUTL_TEST_LATE_WRITE" ) &
            export PATH=/beutl-probe-with-child:/usr/bin:/bin
            """);

        string? path = await AgentBinaryLocator.ReadLoginPathAsync(shell, start =>
        {
            start.Environment["HOME"] = home.Path;
            start.Environment["ZDOTDIR"] = home.Path;
            start.Environment["BEUTL_TEST_LATE_WRITE"] = marker;
        }, TimeSpan.FromSeconds(1));

        Assert.That(path?.Split(Path.PathSeparator), Does.Contain("/beutl-probe-with-child"));
        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        Assert.That(File.Exists(marker), Is.False);
    }

    private sealed class TemporaryShellHome : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("beutl-agent-shell-");

        public string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private static string WriteExecutable(string directory, string command, string? script = null)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, OperatingSystem.IsWindows() ? command + ".cmd" : command);
        File.WriteAllText(path, script ?? (OperatingSystem.IsWindows() ? "@echo off\r\n" : "#!/bin/sh\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [TestCase(".cmd")]
    [TestCase(".bat")]
    public async Task ReadsSupportedCliVersionAndRefreshesWhenTheExecutableChanges(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-cli-version-");
        try
        {
            string path = Path.Combine(directory.FullName, "cli %PATH% & !" + extension);
            WriteVersion("2.0.9");
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = path };
            var locator = new AgentBinaryLocator();
            var outdated = await locator.ProbeAsync(provider);
            Assert.Multiple(() =>
            {
                Assert.That(outdated.CliVersion, Is.EqualTo("2.0.9"));
                Assert.That(outdated.IsOutdated, Is.True);
            });

            DateTime originalTimestamp = File.GetLastWriteTimeUtc(path);
            WriteVersion("2.1.355");
            File.SetLastWriteTimeUtc(path, originalTimestamp);
            Assert.That((await locator.ProbeAsync(provider)).CliVersion, Is.EqualTo("2.0.9"));
            File.SetLastWriteTimeUtc(path, originalTimestamp.AddSeconds(3));
            var supported = await locator.ProbeAsync(provider);
            Assert.Multiple(() =>
            {
                Assert.That(supported.CliVersion, Is.EqualTo("2.1.355"));
                Assert.That(supported.IsOutdated, Is.False);
            });
            Assert.That((await new AgentBinaryLocator(probeVersions: false).ProbeAsync(provider)).CliVersion, Is.Null);

            void WriteVersion(string version)
            {
                File.WriteAllText(path, OperatingSystem.IsWindows()
                    ? $"@echo off\r\necho {version} (Claude Code)\r\n"
                    : $"#!/bin/sh\nprintf '%s\\n' '{version} (Claude Code)'\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ResolvesConfiguredPathAndChecksExecutableBit()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-locator-");
        try
        {
            string command = Path.Combine(directory.FullName, OperatingSystem.IsWindows() ? "my-agent.cmd" : "my-agent");
            File.WriteAllText(command, "");
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(AgentBinaryLocator.Resolve("my-agent", directory.FullName), Is.Null);
                File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var descriptor = new AgentCustomProviderConfig("test", "Test agent", "my-agent", [],
                new Dictionary<string, string> { ["PATH"] = directory.FullName }).ToDescriptor();
            var result = await new AgentBinaryLocator().ProbeAsync(descriptor);
            Assert.Multiple(() =>
            {
                Assert.That(result.IsAvailable, Is.True);
                Assert.That(result.ExecutablePath, Is.EqualTo(command));
                Assert.That(AgentBinaryLocator.Resolve(command, null), Is.EqualTo(command));
                Assert.That(AgentBinaryLocator.Resolve("missing", directory.FullName), Is.Null);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Platform("Win")]
    public void PrefersExecutableOverCommandShimInSameDirectory()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-pathext-");
        try
        {
            string executable = Path.Combine(directory.FullName, "codex.exe");
            File.WriteAllText(executable, "");
            File.WriteAllText(Path.Combine(directory.FullName, "codex.cmd"), "");
            Assert.That(AgentBinaryLocator.Resolve("codex", directory.FullName), Is.EqualTo(executable));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
