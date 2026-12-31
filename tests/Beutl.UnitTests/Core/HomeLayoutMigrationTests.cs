namespace Beutl.UnitTests.Core;

public class HomeLayoutMigrationTests
{
    private static readonly string[] s_copied =
        ["settings.json", "preferences.json", "keymap.json", "output-presets.json", "dock-layout-presets.json"];

    private string _home = null!;

    [SetUp]
    public void SetUp() => _home = Directory.CreateTempSubdirectory("beutl-home-migration-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_home, recursive: true);

    [Test]
    public void Everything_is_moved_and_the_settings_are_left_for_earlier_versions_too()
    {
        WriteFormerHome();

        HomeLayoutMigrationResult result = Run();

        Assert.That(result.Failures, Is.Empty);
        Assert.That(result.IsPostponed, Is.False);
        Assert.That(result.Placed, Is.EquivalentTo(HomeLayout.Entries));
        foreach (string entry in HomeLayout.Entries)
        {
            Assert.That(HomeLayout.GetPath(_home, entry), Is.EqualTo(HomeLayout.GetPlacedPath(_home, entry)));
            Assert.That(ReadEntry(HomeLayout.GetPath(_home, entry)), Is.EqualTo(entry));
            Assert.That(Path.Exists(Path.Combine(_home, entry)), Is.EqualTo(s_copied.Contains(entry)), entry);
        }

        // Two copies of the sign-in would end it, and the package list belongs to the packages beside it.
        Assert.That(File.ReadAllText(Path.Combine(_home, "user.json")), Is.EqualTo("user"));
        Assert.That(File.ReadAllText(Path.Combine(_home, "installedPackages.json")), Is.EqualTo("[]"));
        Assert.That(File.ReadAllText(Path.Combine(_home, "materials", "song.mp3")), Is.EqualTo("song"));
        Assert.That(
            Directory.GetDirectories(_home).Select(Path.GetFileName),
            Is.EquivalentTo(new[] { "cache", "components", "config", "materials", "state" }));
        Assert.That(Directory.GetFiles(_home, "*.tmp", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public void A_copy_can_be_read_by_nobody_else_either()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows takes the permissions from the folder.");
            return;
        }

        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        string settings = Path.Combine(_home, "settings.json");
        File.WriteAllText(settings, "{}");
        File.SetUnixFileMode(settings, Private);

        Run();

        Assert.That(File.GetUnixFileMode(HomeLayout.GetPath(_home, HomeLayout.Settings)), Is.EqualTo(Private));
    }

    // Otherwise a user who deletes the settings to begin anew would get old ones back.
    [Test]
    public void The_copy_for_earlier_versions_is_not_read_again()
    {
        WriteFormerHome();
        Run();
        File.Delete(HomeLayout.GetPath(_home, HomeLayout.Settings));

        HomeLayoutMigrationResult second = Run();

        Assert.That(second.Placed, Is.Empty);
        Assert.That(File.Exists(HomeLayout.GetPath(_home, HomeLayout.Settings)), Is.False);
    }

    [Test]
    public void Nothing_moves_while_another_Beutl_runs()
    {
        WriteFormerHome();

        HomeLayoutMigrationResult first = Run(isInUse: true);
        string[] pathsMeanwhile = [.. HomeLayout.Entries.Select(entry => HomeLayout.GetPath(_home, entry))];
        HomeLayoutMigrationResult second = Run();

        Assert.That(first.IsPostponed, Is.True);
        Assert.That(first.Placed, Is.Empty);
        Assert.That(pathsMeanwhile, Is.EqualTo(HomeLayout.Entries.Select(entry => Path.Combine(_home, entry))));
        Assert.That(second.Placed, Is.EquivalentTo(HomeLayout.Entries));
    }

    // Its process can have any name, as `dotnet Beutl.dll` does.
    [TestCase("")]
    [TestCase("state")]
    public void Nothing_moves_while_a_window_is_open_on_the_home(string folder)
    {
        WriteFormerHome();
        string lease = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, folder)).FullName, ".agent-attachments.lock");

        HomeLayoutMigrationResult first;
        using (File.Open(lease, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read))
            first = Run();
        HomeLayoutMigrationResult second = Run();

        Assert.That((first.IsPostponed, first.Placed.Count), Is.EqualTo((true, 0)));
        Assert.That(second.Placed, Is.EquivalentTo(HomeLayout.Entries));
    }

    [Test]
    public void What_was_moved_is_found_even_when_that_could_not_be_recorded()
    {
        WriteFormerHome();
        string marker = HomeLayout.GetMarkerPath(_home);

        HomeLayoutMigrationResult first = HomeLayoutMigration.Run(_home, () => false, beforeMoves: () =>
        {
            File.Delete(marker);
            Directory.CreateDirectory(marker);
        });
        string threads = HomeLayout.GetPath(_home, HomeLayout.AgentThreads);
        Directory.Delete(marker);
        HomeLayoutMigrationResult second = Run();

        Assert.That(first.Failures.Select(failure => failure.Entry), Is.EqualTo(new[] { "home-layout.json" }));
        Assert.That(threads, Is.EqualTo(HomeLayout.GetPlacedPath(_home, HomeLayout.AgentThreads)));
        Assert.That(ReadEntry(threads), Is.EqualTo("agent-threads"));
        Assert.That(second.Failures, Is.Empty);
        Assert.That(HomeLayout.ReadMarker(_home), Is.EquivalentTo(HomeLayout.Entries));
    }

    [Test]
    public void What_cannot_be_moved_is_used_where_it_is_until_a_later_start_moves_it()
    {
        WriteFormerHome();
        string obstacle = Path.Combine(_home, "components");
        File.WriteAllText(obstacle, "a file has the name of the folder");

        HomeLayoutMigrationResult first = Run();
        string meanwhile = HomeLayout.GetPath(_home, HomeLayout.Cef);
        File.Delete(obstacle);
        HomeLayoutMigrationResult second = Run();

        Assert.That(first.Failures.Select(failure => failure.Entry), Is.EquivalentTo(new[] { "cef", "node", "onnxruntime", "matting-models", "speech-models" }));
        Assert.That(meanwhile, Is.EqualTo(Path.Combine(_home, "cef")));
        Assert.That(Directory.Exists(meanwhile), Is.False);
        Assert.That(second.Placed, Is.EquivalentTo(new[] { "cef", "node", "onnxruntime", "matting-models", "speech-models" }));
        Assert.That(ReadEntry(HomeLayout.GetPath(_home, HomeLayout.Cef)), Is.EqualTo("cef"));
    }

    [Test]
    public void A_start_after_an_interrupted_one_goes_on()
    {
        WriteFormerHome();
        // As an interruption leaves it: the record names nothing yet, one folder has moved and one file is copied.
        HomeLayout.WriteMarker(_home, []);
        Directory.Move(Path.Combine(_home, "agent-threads"), HomeLayout.GetPlacedPath(_home, HomeLayout.AgentThreads));
        Directory.CreateDirectory(Path.Combine(_home, "config"));
        File.WriteAllText(HomeLayout.GetPlacedPath(_home, HomeLayout.Settings), "the copy");

        HomeLayoutMigrationResult result = Run();

        Assert.That(result.Failures, Is.Empty);
        Assert.That(HomeLayout.ReadMarker(_home), Is.EquivalentTo(HomeLayout.Entries));
        Assert.That(ReadEntry(HomeLayout.GetPath(_home, HomeLayout.AgentThreads)), Is.EqualTo("agent-threads"));
        Assert.That(File.ReadAllText(HomeLayout.GetPath(_home, HomeLayout.Settings)), Is.EqualTo("the copy"));
    }

    // Otherwise it would begin a second set of threads in the old place, which a later start does not take over.
    [Test]
    public void What_an_interrupted_start_moved_is_used_there_while_the_rest_has_to_wait()
    {
        WriteFormerHome();
        HomeLayout.WriteMarker(_home, []);
        Directory.Move(Path.Combine(_home, "agent-threads"), HomeLayout.GetPlacedPath(_home, HomeLayout.AgentThreads));

        HomeLayoutMigrationResult result = Run(isInUse: true);

        Assert.That((result.IsPostponed, result.Placed.Count), Is.EqualTo((true, 0)));
        Assert.That(ReadEntry(HomeLayout.GetPath(_home, HomeLayout.AgentThreads)), Is.EqualTo("agent-threads"));
        Assert.That(HomeLayout.GetPath(_home, HomeLayout.Browser), Is.EqualTo(Path.Combine(_home, "browser")));
        Assert.That(HomeLayout.ReadMarker(_home), Is.EqualTo(new[] { HomeLayout.AgentThreads }));
    }

    [Test]
    public void What_the_removed_AI_features_left_goes_but_not_what_the_user_wrote()
    {
        WriteFormerHome();
        Write("{}", "ai", "workflow-journal", "mutation.lock");
        Write("", "ai-prompts.migrated");
        Write("", "ai-prompts.migrated.lock");
        Write("", "ai-caption-drafts", "A.json.lock");
        Write("a prompt", "ai-prompts", "A.json");

        HomeLayoutMigrationResult result = Run();

        Assert.That(result.Failures, Is.Empty);
        Assert.That(
            Directory.GetFileSystemEntries(_home, "ai*").Select(Path.GetFileName), Is.EquivalentTo(new[] { "ai-prompts" }));
        Assert.That(File.ReadAllText(Path.Combine(_home, "ai-prompts", "A.json")), Is.EqualTo("a prompt"));
    }

    [Test]
    public void A_path_from_before_the_move_leads_to_the_file()
    {
        WriteFormerHome();
        string former = Path.Combine(_home, "agent-threads", "attachments", "paste-1.png");
        Write("picture", "agent-threads", "attachments", "paste-1.png");
        Assert.That(HomeLayout.ResolveFormerPath(former, HomeLayout.AgentThreads), Is.EqualTo(former));

        Run();

        string placed = Path.Combine(_home, "state", "agent-threads", "attachments", "paste-1.png");
        Assert.That(HomeLayout.ResolveFormerPath(former, HomeLayout.AgentThreads), Is.EqualTo(placed));
        Assert.That(HomeLayout.ResolveFormerPath(placed, HomeLayout.AgentThreads), Is.EqualTo(placed));
        string missing = Path.Combine(_home, "agent-threads", "attachments", "paste-2.png");
        Assert.That(HomeLayout.ResolveFormerPath(missing, HomeLayout.AgentThreads), Is.EqualTo(missing));
        Assert.That(HomeLayout.ResolveFormerPath("", HomeLayout.AgentThreads), Is.Empty);
        Assert.That(HomeLayout.ResolveFormerPath("agent-threads", HomeLayout.AgentThreads), Is.EqualTo("agent-threads"));
    }

    private HomeLayoutMigrationResult Run(bool isInUse = false) => HomeLayoutMigration.Run(_home, () => isInUse);

    // A home as an earlier version has it. What is in each entry says which one it is.
    private void WriteFormerHome()
    {
        foreach (string entry in HomeLayout.Entries)
        {
            if (Path.HasExtension(entry))
                Write(entry, entry);
            else
                Write(entry, entry, "content.txt");
        }

        Write("user", "user.json");
        Write("[]", "installedPackages.json");
        Write("song", "materials", "song.mp3");
    }

    private void Write(string content, params string[] path)
    {
        string file = Path.Combine([_home, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private static string ReadEntry(string path)
        => File.ReadAllText(Path.HasExtension(path) ? path : Path.Combine(path, "content.txt"));
}
