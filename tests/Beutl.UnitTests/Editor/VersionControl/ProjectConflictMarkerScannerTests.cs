using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class ProjectConflictMarkerScannerTests
{
    private const string LfConflict = "<<<<<<< ours\n{\"value\":1}\n=======\n{\"value\":2}\n>>>>>>> theirs\n";

    private string _root = null!;
    private string _outsideRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            $"beutl-conflict-scan-{Guid.NewGuid():N}");
        _outsideRoot = $"{_root}-outside";
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outsideRoot);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        if (Directory.Exists(_outsideRoot))
        {
            Directory.Delete(_outsideRoot, recursive: true);
        }
    }

    [Test]
    public async Task FindFirstAsync_scans_only_project_file_types_for_conflict_markers()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string conflictFile = Path.Combine(_root, "elements", "conflict.belm");
        Directory.CreateDirectory(Path.GetDirectoryName(conflictFile)!);
        await File.WriteAllTextAsync(projectFile, "{\"value\":\"<<<<<<<without-space\"}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "ignored.txt"),
            LfConflict);
        await File.WriteAllTextAsync(conflictFile, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(conflictFile));
    }

    // Such as another user's home with mode 711 above the project.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task FindFirstAsync_scans_a_project_under_a_folder_that_cannot_be_listed()
    {
        string parent = Path.Combine(_root, "parent");
        string projectFile = Path.Combine(parent, "project", "project.bep");
        string conflictFile = Path.Combine(parent, "project", "elements", "conflict.belm");
        Directory.CreateDirectory(Path.GetDirectoryName(conflictFile)!);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(conflictFile, LfConflict);
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");

                string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
                    projectFile,
                    CancellationToken.None);

                Assert.That(result, Is.EqualTo(conflictFile));
            }
            finally
            {
                File.SetUnixFileMode(parent, mode);
            }
        }
    }

    [Test]
    public async Task FindFirstAsync_scans_a_scenes_media_fingerprint_file_but_no_other_json()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string sceneFile = Path.Combine(_root, "Intro", "Intro.scene");
        string fingerprintFile = Beutl.ProjectSystem.MediaFingerprintFile.GetPath(sceneFile);
        Directory.CreateDirectory(Path.GetDirectoryName(sceneFile)!);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(sceneFile, "{}\n");
        // Scanned first if any JSON file counted.
        await File.WriteAllTextAsync(Path.Combine(_root, "Intro", "Assets.json"), LfConflict);
        await File.WriteAllTextAsync(fingerprintFile, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(fingerprintFile));
    }

    [Test]
    public async Task FindFirstAsync_scans_the_projects_color_palette_file()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string paletteFile = ProjectColorPaletteFile.GetPath(projectFile);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(paletteFile, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(paletteFile));
    }

    [Test]
    public async Task FindFirstAsync_applies_the_per_file_budget_at_the_marker_boundary()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string sidecar = Path.Combine(_root, "elements", "layout.belm");
        Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        string prefix = new string('x', 32) + '\n';
        string contents = prefix + LfConflict;
        await File.WriteAllTextAsync(sidecar, contents);
        int endMarkerOffset = contents.IndexOf(">>>>>>> theirs", StringComparison.Ordinal);
        long completeMarkerLength = System.Text.Encoding.UTF8.GetByteCount(
            contents.AsSpan(0, contents.Length - 1));
        long incompleteMarkerLength = System.Text.Encoding.UTF8.GetByteCount(
            contents.AsSpan(0, endMarkerOffset + 6));

        string? complete = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None,
            completeMarkerLength,
            maxBytesPerInvocation: 4096);
        string? incomplete = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None,
            incompleteMarkerLength,
            maxBytesPerInvocation: 4096);

        Assert.Multiple(() =>
        {
            Assert.That(complete, Is.EqualTo(sidecar));
            Assert.That(incomplete, Is.Null);
        });
    }

    [Test]
    public async Task FindFirstAsync_uses_stable_known_file_order_for_the_total_budget()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string firstFile = Path.Combine(_root, "a.scene");
        string conflictFile = Path.Combine(_root, "b.scene");
        const string firstContents = "abcdefghijklmnopqrstuvwxyz0123456789\n";
        const string projectContents = "{}\n";
        await File.WriteAllTextAsync(projectFile, projectContents);
        await File.WriteAllTextAsync(firstFile, firstContents);
        await File.WriteAllTextAsync(conflictFile, LfConflict);
        long totalBudget = System.Text.Encoding.UTF8.GetByteCount(projectContents)
                           + System.Text.Encoding.UTF8.GetByteCount(firstContents)
                           + 6;

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None,
            maxBytesPerFile: 4096,
            maxBytesPerInvocation: totalBudget);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_prioritizes_the_main_project_over_other_documents()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string otherScene = Path.Combine(_root, "a.scene");
        await File.WriteAllTextAsync(projectFile, LfConflict);
        await File.WriteAllTextAsync(otherScene, string.Concat(Enumerable.Repeat(LfConflict, 8)));

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None,
            maxBytesPerFile: System.Text.Encoding.UTF8.GetByteCount(LfConflict),
            maxBytesPerInvocation: System.Text.Encoding.UTF8.GetByteCount(LfConflict));

        Assert.That(result, Is.EqualTo(projectFile));
    }

    [Test]
    public async Task FindFirstAsync_reads_the_project_file_once_before_reserving_bytes()
    {
        // The walk reaches a.bep again, before b.scene; reading it twice would spend the budget.
        string projectFile = Path.Combine(_root, "a.bep");
        string conflictFile = Path.Combine(_root, "b.scene");
        string projectContents = new('x', System.Text.Encoding.UTF8.GetByteCount(LfConflict));
        await File.WriteAllTextAsync(projectFile, projectContents);
        await File.WriteAllTextAsync(conflictFile, LfConflict);
        long totalBudget = System.Text.Encoding.UTF8.GetByteCount(projectContents)
                           + System.Text.Encoding.UTF8.GetByteCount(LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None,
            maxBytesPerFile: 4096,
            maxBytesPerInvocation: totalBudget);

        Assert.That(result, Is.EqualTo(conflictFile));
    }

    [Test]
    public async Task FindFirstAsync_returns_null_for_project_files_without_a_marker()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "scene.scene"),
            "{\"title\":\"safe\"}\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_prunes_metadata_directories_before_scanning_files()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string gitDirectory = Path.Combine(_root, ".git");
        string beutlDirectory = Path.Combine(_root, ".beutl");
        Directory.CreateDirectory(gitDirectory);
        Directory.CreateDirectory(beutlDirectory);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(gitDirectory, "conflict.scene"),
            LfConflict);
        await File.WriteAllTextAsync(
            Path.Combine(beutlDirectory, "conflict.belm"),
            LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(ProjectConflictMarkerScanner.ShouldDescendInto(gitDirectory), Is.False);
            Assert.That(ProjectConflictMarkerScanner.ShouldDescendInto(beutlDirectory), Is.False);
        });
    }

    [Test]
    public void Metadata_directory_pruning_follows_the_actual_volume_casing_rules()
    {
        string gitDirectory = Path.Combine(_root, ".git");
        string alternateDirectory = Path.Combine(_root, ".Git");
        Directory.CreateDirectory(gitDirectory);
        bool volumeFoldsCase = Directory.Exists(alternateDirectory);
        if (!volumeFoldsCase)
        {
            Directory.CreateDirectory(alternateDirectory);
        }

        Assert.That(
            ProjectConflictMarkerScanner.ShouldDescendInto(alternateDirectory),
            Is.EqualTo(!volumeFoldsCase));
    }

    [Test]
    public async Task FindFirstAsync_scans_project_sidecars_under_resources()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string resourcesDirectory = Path.Combine(_root, "resources", "nested");
        string conflictFile = Path.Combine(resourcesDirectory, "conflict.BELM");
        Directory.CreateDirectory(resourcesDirectory);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(Path.Combine(resourcesDirectory, "ignored.txt"), LfConflict);
        await File.WriteAllTextAsync(conflictFile, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(conflictFile));
            Assert.That(
                ProjectConflictMarkerScanner.ShouldDescendInto(
                    Path.Combine(_root, "resources")),
                Is.True);
        });
    }

    [TestCase("bin")]
    [TestCase("node_modules")]
    [TestCase("obj")]
    [TestCase("packages")]
    public async Task FindFirstAsync_scans_project_files_under_common_directory_names(
        string directoryName)
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string directory = Path.Combine(_root, directoryName, "nested");
        string conflictFile = Path.Combine(directory, "conflict.scene");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(conflictFile, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(conflictFile));
            Assert.That(
                ProjectConflictMarkerScanner.ShouldDescendInto(
                    Path.Combine(_root, directoryName)),
                Is.True);
        });
    }

    [Test]
    public async Task FindFirstAsync_rejects_a_project_file_symbolic_link_outside_the_project_root()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string outsideFile = Path.Combine(_outsideRoot, "outside.scene");
        string linkedFile = Path.Combine(_root, "linked.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(outsideFile, LfConflict);
        try
        {
            File.CreateSymbolicLink(linkedFile, outsideFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Creating symbolic links is not supported in this environment.");
        }

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_skips_a_cyclic_symbolic_link_with_a_project_extension()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string cyclicFile = Path.Combine(_root, "broken.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        try
        {
            File.CreateSymbolicLink(cyclicFile, Path.GetFileName(cyclicFile));
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or PlatformNotSupportedException)
        {
            Assert.Ignore("Creating symbolic links is not supported in this environment.");
        }

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_does_not_descend_into_a_symbolic_link_directory()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string outsideFile = Path.Combine(_outsideRoot, "outside.scene");
        string linkedDirectory = Path.Combine(_root, "linked-assets");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(outsideFile, LfConflict);
        try
        {
            Directory.CreateSymbolicLink(linkedDirectory, _outsideRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Creating symbolic links is not supported in this environment.");
        }

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(ProjectConflictMarkerScanner.ShouldDescendInto(linkedDirectory), Is.False);
        });
    }

    [Test]
    public async Task FindFirstAsync_finds_a_complete_marker_triplet_across_a_scan_chunk_boundary()
    {
        const int scanChunkSize = 4096;
        string projectFile = Path.Combine(_root, "project.bep");
        string conflictFile = Path.Combine(_root, "boundary.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            conflictFile,
            $"{new string('x', scanChunkSize - 4)}\n{LfConflict}");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(conflictFile));
    }

    [Test]
    public async Task FindFirstAsync_accepts_a_UTF8_BOM_before_the_first_marker()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string conflictFile = Path.Combine(_root, "bom.scene");
        byte[] markerBytes = System.Text.Encoding.UTF8.GetBytes(LfConflict);
        byte[] conflictBytes = new byte[3 + markerBytes.Length];
        conflictBytes[0] = 0xef;
        conflictBytes[1] = 0xbb;
        conflictBytes[2] = 0xbf;
        markerBytes.CopyTo(conflictBytes, 3);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllBytesAsync(conflictFile, conflictBytes);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(conflictFile));
    }

    [Test]
    public async Task FindFirstAsync_ignores_marker_text_inside_JSON_strings()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        await File.WriteAllTextAsync(
            projectFile,
            """
            {
              "literal": "prefix <<<<<<< ours ======= >>>>>>> theirs",
              "escaped": "<<<<<<<<< ours\n=========\n>>>>>>>>> theirs"
            }
            """);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_requires_markers_at_line_boundaries()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string sceneFile = Path.Combine(_root, "embedded.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            sceneFile,
            "prefix <<<<<<< ours\n=======\n>>>>>>> theirs\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_requires_a_complete_ordered_marker_triplet()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "start-only.scene"),
            "<<<<<<< ours\n{\"value\":1}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "missing-separator.scene"),
            "<<<<<<< ours\n{\"value\":1}\n>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "missing-end.scene"),
            "<<<<<<< ours\n{\"value\":1}\n=======\n{\"value\":2}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "wrong-order.scene"),
            "<<<<<<< ours\n>>>>>>> theirs\n=======\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "invalid-separator.scene"),
            "<<<<<<< ours\n========\n>>>>>>> theirs\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_requires_the_same_marker_run_length()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "separator-mismatch.scene"),
            "<<<<<<<<< ours\n{\"value\":1}\n=======\n{\"value\":2}\n>>>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "end-mismatch.scene"),
            "<<<<<<<<< ours\n{\"value\":1}\n=========\n{\"value\":2}\n>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "start-mismatch.scene"),
            "<<<<<<< ours\n{\"value\":1}\n=========\n{\"value\":2}\n>>>>>>>>> theirs\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_requires_labels_on_start_and_end_marker_lines()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "missing-start-label.scene"),
            "<<<<<<< \n=======\n>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "missing-end-label.scene"),
            "<<<<<<< ours\n=======\n>>>>>>> \n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "whitespace-start-label.scene"),
            "<<<<<<<  \t \n=======\n>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "whitespace-end-label.scene"),
            "<<<<<<< ours\n=======\n>>>>>>> \t  \n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "unicode-whitespace-start-label.scene"),
            "<<<<<<< \u00a0\u3000\n=======\n>>>>>>> theirs\n");
        await File.WriteAllTextAsync(
            Path.Combine(_root, "unicode-whitespace-end-label.scene"),
            "<<<<<<< ours\n=======\n>>>>>>> \u00a0\u3000\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [TestCase(7, false)]
    [TestCase(7, true)]
    [TestCase(9, false)]
    [TestCase(9, true)]
    public async Task FindFirstAsync_accepts_default_and_non_default_markers_at_file_boundaries(
        int markerSize,
        bool useCrLf)
    {
        string lineEnding = useCrLf ? "\r\n" : "\n";
        string projectFile = Path.Combine(_root, "project.bep");
        string conflictFile = Path.Combine(_root, "conflict.scene");
        string startMarker = new('<', markerSize);
        string separatorMarker = new('=', markerSize);
        string endMarker = new('>', markerSize);
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            conflictFile,
            $"{startMarker} ours{lineEnding}{{\"value\":1}}{lineEnding}{separatorMarker}{lineEnding}{{\"value\":2}}{lineEnding}{endMarker} theirs");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.EqualTo(conflictFile));
    }

    [TestCase(1)]
    [TestCase(6)]
    public async Task FindFirstAsync_rejects_markers_shorter_than_git_minimum(int markerSize)
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string conflictFile = Path.Combine(_root, "conflict.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(
            conflictFile,
            $"{new string('<', markerSize)} ours\n{{\"value\":1}}\n{new string('=', markerSize)}\n{{\"value\":2}}\n{new string('>', markerSize)} theirs\n");

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_returns_null_for_a_large_single_line_without_a_marker()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string largeFile = Path.Combine(_root, "large.scene");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(largeFile, new string('x', 2 * 1024 * 1024));

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task FindFirstAsync_scans_a_document_the_project_no_longer_references()
    {
        string projectFile = Path.Combine(_root, "project.bep");
        string staleScene = Path.Combine(_root, "archive", "old.scene");
        Directory.CreateDirectory(Path.GetDirectoryName(staleScene)!);
        Beutl.Serialization.CoreSerializer.StoreToUri(new Beutl.Project(), new Uri(projectFile));
        await File.WriteAllTextAsync(staleScene, LfConflict);

        string? result = await ProjectConflictMarkerScanner.FindFirstAsync(
            projectFile,
            CancellationToken.None);

        // The scan does not read the project to learn what it uses, so a stale draft is reported
        // too; a conflicted file is worth resolving either way.
        Assert.That(result, Is.EqualTo(staleScene));
    }
}
