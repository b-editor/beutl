using Beutl.Serialization;

namespace Beutl.UnitTests.Core;

[TestFixture]
public class SharedMediaFoldersTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl_shared_folders_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [TestCase("footage")]
    [TestCase("My Footage")]
    [TestCase("a#b")]
    [TestCase("50%20off")]
    [TestCase("a%41")]
    [TestCase("シーン")]
    [TestCase("シーン #1")]
    [TestCase(".hidden")]
    [TestCase("a..b")]
    public void IsValidName_AcceptsAUsableFolderName(string name)
    {
        Assert.That(SharedMediaFolders.IsValidName(name), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(".")]
    [TestCase("..")]
    [TestCase("a/b")]
    [TestCase("a\\b")]
    [TestCase("a:b")]
    [TestCase("a*b")]
    [TestCase("a?b")]
    [TestCase("a<b")]
    [TestCase("a>b")]
    [TestCase("a|b")]
    [TestCase("a\"b")]
    [TestCase("line\nbreak")]
    [TestCase("control\u001f")]
    [TestCase("ends with a dot.")]
    [TestCase("ends with a space ")]
    public void IsValidName_RejectsANameThatIsNotAFolderNameOnEveryOS(string? name)
    {
        Assert.That(SharedMediaFolders.IsValidName(name), Is.False);
    }

    [Test]
    public void IsValidName_RejectsMoreThan255Characters()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SharedMediaFolders.IsValidName(new string('a', 255)), Is.True);
            Assert.That(SharedMediaFolders.IsValidName(new string('a', 256)), Is.False);
        });
    }

    [TestCase("beutl-media:footage/a.png", true)]
    [TestCase("BEUTL-MEDIA:footage/a.png", true)]
    [TestCase("file:///tmp/a.png", false)]
    [TestCase("beutl-media", false)]
    [TestCase(null, false)]
    public void IsReference_ChecksTheSchemeIgnoringItsCase(string? value, bool expected)
    {
        Assert.That(SharedMediaFolders.IsReference(value), Is.EqualTo(expected));
    }

    [Test]
    public void Default_HasNoNamedLocationsAndADefaultRootUnderTheUsersFolders()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SharedMediaFolders.Default.Locations, Is.Empty);
            Assert.That(Path.IsPathFullyQualified(SharedMediaFolders.Default.DefaultRoot), Is.True);
            Assert.That(Path.GetFileName(SharedMediaFolders.Default.DefaultRoot), Is.EqualTo("Beutl Media"));
            Assert.That(
                SharedMediaFolders.Default.GetLocation("footage"),
                Is.EqualTo(Path.Combine(SharedMediaFolders.Default.DefaultRoot, "footage"))
            );
        });
    }

    [Test]
    public void Constructor_NormalizesPathsAndComparesNamesOrdinally()
    {
        string directory = Path.Combine(_root, "Footage", "Nested");
        Directory.CreateDirectory(directory);
        var folders = new SharedMediaFolders(
            [
                new("Footage", Path.Combine(directory, ".", "..") + Path.DirectorySeparatorChar),
                new("footage", Path.Combine(_root, "other")),
            ],
            Path.Combine(_root, "default") + Path.DirectorySeparatorChar
        );

        Assert.Multiple(() =>
        {
            Assert.That(folders.Locations["Footage"], Is.EqualTo(Path.Combine(_root, "Footage")));
            Assert.That(folders.Locations["footage"], Is.EqualTo(Path.Combine(_root, "other")));
            Assert.That(folders.DefaultRoot, Is.EqualTo(Path.Combine(_root, "default")));
            Assert.That(folders.GetLocation("missing"), Is.EqualTo(Path.Combine(_root, "default", "missing")));
            Assert.Throws<ArgumentException>(() => folders.GetLocation("a/b"));
        });
    }

    [Test]
    public void Constructor_RejectsAnInvalidNameANonAbsolutePathADuplicateNameAndAnInvalidDefaultRoot()
    {
        string root = Path.Combine(_root, "default");

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                new SharedMediaFolders([new("a/b", Path.Combine(_root, "f"))], root)
            );
            Assert.Throws<ArgumentException>(() => new SharedMediaFolders([new("footage", "relative/folder")], root));
            Assert.Throws<ArgumentException>(() =>
                new SharedMediaFolders([new("footage", _root), new("footage", _root)], root)
            );
            Assert.Throws<ArgumentException>(() => new SharedMediaFolders([], "relative/default"));
        });
    }

    [Test]
    public void TryGetFolder_ChoosesTheInnermostFolderAndPrefersANamedLocationOnaTie()
    {
        string outer = Path.Combine(_root, "outer");
        string inner = Path.Combine(outer, "inner");
        string defaultRoot = Path.Combine(_root, "default");
        string defaultFootage = Path.Combine(defaultRoot, "footage");
        Directory.CreateDirectory(inner);
        Directory.CreateDirectory(defaultFootage);
        var folders = new SharedMediaFolders(
            [new("outer", outer), new("inner", inner), new("alias", defaultFootage)],
            defaultRoot
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                folders.TryGetFolder(Path.Combine(inner, "a.png"), out string? name, out string? location),
                Is.True
            );
            Assert.That((name, location), Is.EqualTo(("inner", inner)));
            Assert.That(folders.TryGetFolder(Path.Combine(outer, "b.png"), out name, out location), Is.True);
            Assert.That((name, location), Is.EqualTo(("outer", outer)));
            Assert.That(folders.TryGetFolder(Path.Combine(defaultFootage, "c.png"), out name, out location), Is.True);
            Assert.That((name, location), Is.EqualTo(("alias", defaultFootage)));
        });
    }

    [Test]
    public void TryGetFolder_UsesASubfolderOfTheDefaultRootItsOwnName()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string footage = Path.Combine(defaultRoot, "footage");
        var folders = new SharedMediaFolders([], defaultRoot);

        Assert.Multiple(() =>
        {
            Assert.That(
                folders.TryGetFolder(Path.Combine(footage, "a.png"), out string? name, out string? location),
                Is.True
            );
            Assert.That((name, location), Is.EqualTo(("footage", footage)));
            Assert.That(folders.TryGetFolder(Path.Combine(footage, "sub", "b.png"), out name, out location), Is.True);
            Assert.That((name, location), Is.EqualTo(("footage", footage)));
            Assert.That(folders.TryGetFolder(Path.Combine(defaultRoot, "c.png"), out name, out location), Is.False);
            Assert.That((name, location), Is.EqualTo(((string?)null, (string?)null)));
        });
    }

    [Test]
    public void TryGetFolder_IgnoresADefaultRootFolderWhoseNameThisComputerKeepsElsewhere()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string external = Path.Combine(_root, "external", "footage");
        var folders = new SharedMediaFolders([new("footage", external)], defaultRoot);
        Uri shadowed = UriHelper.CreateFromPath(Path.Combine(defaultRoot, "footage", "logo.png"));

        Assert.Multiple(() =>
        {
            Assert.That(folders.TryGetFolder(shadowed.LocalPath, out string? name, out string? location), Is.False);
            Assert.That((name, location), Is.EqualTo(((string?)null, (string?)null)));
            Assert.That(folders.TryCreateReference(shadowed, out Uri? reference), Is.False);
            Assert.That(reference, Is.Null);
            Assert.That(folders.TryGetFolder(Path.Combine(external, "logo.png"), out name, out location), Is.True);
            Assert.That((name, location), Is.EqualTo(("footage", external)));
        });
    }

    [Test]
    public void TryGetFolder_UsesADefaultRootFolderThatThisComputerMapsToItself()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string footage = Path.Combine(defaultRoot, "footage");
        var folders = new SharedMediaFolders([new("footage", footage)], defaultRoot);

        Assert.Multiple(() =>
        {
            Assert.That(
                folders.TryGetFolder(Path.Combine(footage, "a.png"), out string? name, out string? location),
                Is.True
            );
            Assert.That((name, location), Is.EqualTo(("footage", footage)));
        });
    }

    [Test]
    public void TryGetFolder_DoesNotMatchAFolderNameThatOnlySharesAPrefix()
    {
        string parent = Path.Combine(_root, "parent");
        string footage = Path.Combine(parent, "footage");
        string footage2 = Path.Combine(parent, "footage2");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));

        Assert.Multiple(() =>
        {
            Assert.That(
                folders.TryGetFolder(Path.Combine(footage2, "a.png"), out string? name, out string? location),
                Is.False
            );
            Assert.That((name, location), Is.EqualTo(((string?)null, (string?)null)));
            Assert.That(folders.TryGetFolder(Path.Combine(footage, "a.png"), out name, out location), Is.True);
            Assert.That((name, location), Is.EqualTo(("footage", footage)));
            Assert.That(folders.TryGetFolder(footage, out name, out location), Is.False);
        });
    }

    [Test]
    public void TryCreateReference_EscapesEveryNameAndSegmentAndKeepsTheAbsoluteFormTheSame()
    {
        string name = "シーン #1";
        string location = Path.Combine(_root, name);
        string file = Path.Combine(location, "Shared", "50%20off.png");
        var folders = new SharedMediaFolders([new(name, location)], Path.Combine(_root, "default"));

        bool created = folders.TryCreateReference(UriHelper.CreateFromPath(file), out Uri? reference);
        string expected = "beutl-media:%E3%82%B7%E3%83%BC%E3%83%B3%20%231/Shared/50%2520off.png";

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(reference!.AbsoluteUri, Is.EqualTo(expected));
            Assert.That(UriHelper.ToPersistedReference(reference), Is.EqualTo(expected));
            Assert.That(folders.TryCreateReference(new Uri("https://example.test/a.png"), out _), Is.False);
            Assert.That(folders.TryCreateReference(new Uri("file:///outside.png"), out _), Is.False);
            Assert.That(folders.TryCreateReference(new Uri("relative.png", UriKind.Relative), out _), Is.False);
        });
    }

    [TestCase("beutl-media:footage/a.png")]
    [TestCase("BEUTL-MEDIA:footage/a.png")]
    [TestCase("beutl-media:footage/50%2520off.png")]
    public void TryResolve_ResolvesAReferenceToTheFolderThisComputerKeepsItIn(string reference)
    {
        string defaultRoot = Path.Combine(_root, "default");
        string footage = Path.Combine(_root, "named");
        var folders = new SharedMediaFolders([new("footage", footage)], defaultRoot);

        bool resolved = folders.TryResolve(reference, out Uri? fileUri);
        string expectedSegment = reference.EndsWith("%2520off.png", StringComparison.Ordinal)
            ? "50%20off.png"
            : "a.png";

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(fileUri!.LocalPath, Is.EqualTo(Path.Combine(footage, expectedSegment)));
            Assert.That(fileUri.IsFile, Is.True);
        });
    }

    [TestCase("beutl-media:")]
    [TestCase("beutl-media:footage")]
    [TestCase("beutl-media:footage/")]
    [TestCase("beutl-media:footage/../x.png")]
    [TestCase("beutl-media:footage/./x.png")]
    [TestCase("beutl-media:footage//x.png")]
    [TestCase("beutl-media://footage/x.png")]
    [TestCase("beutl-media:a*b/x.png")]
    [TestCase("beutl-media:footage/a%2Fb.png")]
    [TestCase("beutl-media:footage/a%5Cb.png")]
    [TestCase("file:///tmp/a.png")]
    public void TryResolve_RejectsAReferenceThatCannotNameAFile(string reference)
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));

        Assert.That(folders.TryResolve(reference, out Uri? fileUri), Is.False);
        Assert.That(fileUri, Is.Null);
    }

    // A drive is a rooted segment only on Windows, where Path.Combine would start over from it.
    [Test]
    [Platform("Win")]
    public void TryResolve_RejectsADriveSegmentOnWindows()
    {
        var folders = new SharedMediaFolders(
            [new("footage", Path.Combine(_root, "footage"))],
            Path.Combine(_root, "default")
        );

        Assert.That(folders.TryResolve("beutl-media:footage/C:/Windows/win.ini", out _), Is.False);
    }

    [Test]
    public void TryResolve_WithoutALocationUsesTheDefaultRoot()
    {
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([], defaultRoot);

        bool resolved = folders.TryResolve("beutl-media:footage/Shared/logo.png", out Uri? fileUri);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.True);
            Assert.That(fileUri!.LocalPath, Is.EqualTo(Path.Combine(defaultRoot, "footage", "Shared", "logo.png")));
        });
    }

    [Test]
    public void Scope_RestoresThePreviousScope_AndDefaultScopeDoesNothing()
    {
        var first = new SharedMediaFolders([], Path.Combine(_root, "first"));
        var second = new SharedMediaFolders([], Path.Combine(_root, "second"));

        using (SharedMediaFolders.Use(first, Path.Combine(_root, "project")))
        {
            Assert.Multiple(() =>
            {
                Assert.That(SharedMediaFolders.Current, Is.SameAs(first));
                Assert.That(SharedMediaFolders.Effective, Is.SameAs(first));
                Assert.That(SharedMediaFolders.CurrentProjectFolder, Is.EqualTo(Path.Combine(_root, "project")));
            });

            using (SharedMediaFolders.Use(second))
            {
                Assert.Multiple(() =>
                {
                    Assert.That(SharedMediaFolders.Current, Is.SameAs(second));
                    Assert.That(SharedMediaFolders.CurrentProjectFolder, Is.Null);
                    default(SharedMediaFolders.Scope).Dispose();
                    Assert.That(SharedMediaFolders.Current, Is.SameAs(second));
                });
            }

            Assert.That(SharedMediaFolders.Current, Is.SameAs(first));
        }

        Assert.That(SharedMediaFolders.Current, Is.Null);
        Assert.That(SharedMediaFolders.Effective, Is.SameAs(SharedMediaFolders.Default));
    }

    [Test]
    public void Scope_FlowsToAParallelTask()
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));

        using (SharedMediaFolders.Use(folders))
        {
            SharedMediaFolders? seen = null;
            Task.Run(() => seen = SharedMediaFolders.Current).Wait();
            Assert.That(seen, Is.SameAs(folders));
        }
    }

    // A copy, a snapshot or a document for an agent is written outside a scope, and keeps the file's path even for a
    // file that a read would resolve through the default root. The path is never touched, so the real one is safe.
    [Test]
    public void ToSerializedUri_WritesTheSharedFormOnlyInsideAScope()
    {
        Uri file = UriHelper.CreateFromPath(Path.Combine(SharedMediaFolders.Default.DefaultRoot, "footage", "x.png"));
        var baseUri = UriHelper.CreateFromPath(Path.Combine(_root, "project", "Scene", "clip.belm"));

        Uri outside = UriHelper.ToSerializedUri(file, baseUri);
        Uri inside;
        using (SharedMediaFolders.Use(SharedMediaFolders.Default))
        {
            inside = UriHelper.ToSerializedUri(file, baseUri);
        }

        Assert.Multiple(() =>
        {
            Assert.That(UriHelper.ToPersistedReference(outside), Does.Not.StartWith("beutl-media:"));
            Assert.That(
                UriHelper.ResolvePersistedReference(UriHelper.ToPersistedReference(outside), baseUri),
                Is.EqualTo(file)
            );
            Assert.That(UriHelper.ToPersistedReference(inside), Is.EqualTo("beutl-media:footage/x.png"));
        });
    }

    [Test]
    public void WithRemotes_KeepsTheLocationsAndDefaultRootAndGetRemoteReadsThem()
    {
        string footage = Path.Combine(_root, "footage");
        string defaultRoot = Path.Combine(_root, "default");
        var folders = new SharedMediaFolders([new("footage", footage)], defaultRoot);
        const string remote = "https://example.com/media.git";

        SharedMediaFolders withRemotes = folders.WithRemotes([new("footage", remote)]);

        Assert.Multiple(() =>
        {
            Assert.That(withRemotes.Locations, Is.EqualTo(folders.Locations));
            Assert.That(withRemotes.DefaultRoot, Is.EqualTo(folders.DefaultRoot));
            Assert.That(withRemotes.GetRemote("footage"), Is.EqualTo(remote));
            Assert.That(withRemotes.GetRemote("archive"), Is.Null);
            Assert.That(folders.Remotes, Is.Empty);
            Assert.That(SharedMediaFolders.Default.Remotes, Is.Empty);
            Assert.That(SharedMediaFolders.Default.GetRemote("footage"), Is.Null);
        });
    }

    [Test]
    public void WithRemotes_IgnoresInvalidNamesAndEmptyValues()
    {
        var folders = new SharedMediaFolders([], Path.Combine(_root, "default"));

        SharedMediaFolders withRemotes = folders.WithRemotes([
            new("a/b", "https://example.com/invalid.git"),
            new("footage", ""),
            new("archive", "https://example.com/archive.git"),
            new("empty", " "),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(withRemotes.Remotes.Keys, Is.EqualTo(new[] { "archive" }));
            Assert.That(withRemotes.GetRemote("archive"), Is.EqualTo("https://example.com/archive.git"));
            Assert.That(withRemotes.GetRemote("footage"), Is.Null);
            Assert.That(withRemotes.GetRemote("a/b"), Is.Null);
        });
    }

    [Test]
    public void Remotes_ChangeNoResultOfTryGetFolderTryCreateReferenceOrTryResolve()
    {
        string footage = Path.Combine(_root, "footage");
        string file = Path.Combine(footage, "Shared", "logo.png");
        var folders = new SharedMediaFolders([new("footage", footage)], Path.Combine(_root, "default"));
        SharedMediaFolders withRemotes = folders.WithRemotes([new("footage", "https://example.com/media.git")]);

        bool found = withRemotes.TryGetFolder(file, out string? name, out string? location);
        bool created = withRemotes.TryCreateReference(UriHelper.CreateFromPath(file), out Uri? reference);
        bool resolved = withRemotes.TryResolve("beutl-media:footage/Shared/logo.png", out Uri? resolvedUri);

        Assert.Multiple(() =>
        {
            Assert.That(
                found,
                Is.EqualTo(folders.TryGetFolder(file, out string? expectedName, out string? expectedLocation))
            );
            Assert.That((name, location), Is.EqualTo((expectedName, expectedLocation)));
            Assert.That(
                created,
                Is.EqualTo(folders.TryCreateReference(UriHelper.CreateFromPath(file), out Uri? expectedReference))
            );
            Assert.That(reference, Is.EqualTo(expectedReference));
            Assert.That(
                resolved,
                Is.EqualTo(folders.TryResolve("beutl-media:footage/Shared/logo.png", out Uri? expectedUri))
            );
            Assert.That(resolvedUri, Is.EqualTo(expectedUri));
        });
    }
}
