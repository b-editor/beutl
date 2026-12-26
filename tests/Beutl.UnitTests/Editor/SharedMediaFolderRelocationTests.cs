using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class SharedMediaFolderRelocationTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl_shared_relocation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void Moves_a_file_reference_when_the_folder_location_changes()
    {
        string folderA = Path.Combine(_root, "A", "footage");
        string folderB = Path.Combine(_root, "B", "footage");
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(folderA, "Shared", "logo.png");
        (Project project, Scene scene, SourceImage image) = CreateProject(projectDir, [oldPath]);
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);

        IReadOnlyDictionary<string, string> moved = SharedMediaFolderRelocation.Relocate(project, previous, current);

        string newPath = Path.Combine(folderB, "Shared", "logo.png");
        Assert.Multiple(() =>
        {
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(newPath));
            Assert.That(
                moved[UriHelper.CreateFromPath(oldPath).AbsoluteUri],
                Is.EqualTo(UriHelper.CreateFromPath(newPath).AbsoluteUri)
            );
            Assert.That(scene.Uri, Is.Not.Null);
        });
    }

    [Test]
    public void Leaves_a_file_in_an_unchanged_folder_alone()
    {
        string folder = Path.Combine(_root, "footage");
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string path = Path.Combine(folder, "logo.png");
        (Project project, Scene scene, SourceImage image) = CreateProject(projectDir, [path]);
        var previous = new SharedMediaFolders([new("footage", folder)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folder)], defaultRoot);
        scene.SetMediaFingerprints(
            new Dictionary<string, MediaFileFingerprint> { [image.Source.Value!.Uri.AbsoluteUri] = new(4, "AA") }
        );
        string oldKey = scene.MediaFingerprints.Keys.Single();

        IReadOnlyDictionary<string, string> moved = SharedMediaFolderRelocation.Relocate(project, previous, current);

        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.Empty);
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(path));
            Assert.That(scene.MediaFingerprints.Keys, Is.EqualTo(new[] { oldKey }));
        });
    }

    [Test]
    public void Keeps_a_file_inside_the_project_even_when_a_shared_folder_holds_it()
    {
        string shared = Path.Combine(_root, "footage");
        string moved = Path.Combine(_root, "moved");
        string projectDir = Path.Combine(shared, "project");
        string inside = Path.Combine(projectDir, "resources", "inside.png");
        string outside = Path.Combine(shared, "Shared", "elsewhere.png");
        (Project project, Scene _, SourceImage insideImage, SourceImage outsideImage) = CreateProjectWithTwoImages(
            projectDir,
            inside,
            outside
        );
        var previous = new SharedMediaFolders([new("footage", shared)], Path.Combine(_root, "default"));
        var current = new SharedMediaFolders([new("footage", moved)], Path.Combine(_root, "default"));

        SharedMediaFolderRelocation.Relocate(project, previous, current);

        Assert.Multiple(() =>
        {
            Assert.That(insideImage.Source.Value!.Uri.LocalPath, Is.EqualTo(inside));
            Assert.That(
                outsideImage.Source.Value!.Uri.LocalPath,
                Is.EqualTo(Path.Combine(moved, "Shared", "elsewhere.png"))
            );
        });
    }

    [Test]
    public void Moves_a_file_of_a_newly_added_name_from_the_default_root()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string folderB = Path.Combine(_root, "B", "footage");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(defaultRoot, "footage", "Shared", "logo.png");
        (Project project, Scene _, SourceImage image) = CreateProject(projectDir, [oldPath]);
        var previous = new SharedMediaFolders([], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);

        SharedMediaFolderRelocation.Relocate(project, previous, current);

        Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(folderB, "Shared", "logo.png")));
    }

    [Test]
    public void Moves_a_file_of_a_removed_name_to_the_default_root()
    {
        string defaultRoot = Path.Combine(_root, "default");
        string folderA = Path.Combine(_root, "A", "footage");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(folderA, "Shared", "logo.png");
        (Project project, Scene _, SourceImage image) = CreateProject(projectDir, [oldPath]);
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([], defaultRoot);

        SharedMediaFolderRelocation.Relocate(project, previous, current);

        Assert.That(
            image.Source.Value!.Uri.LocalPath,
            Is.EqualTo(Path.Combine(defaultRoot, "footage", "Shared", "logo.png"))
        );
    }

    [Test]
    public void Moves_fingerprints_of_every_scene_including_nested_scenes()
    {
        string folderA = Path.Combine(_root, "A", "footage");
        string folderB = Path.Combine(_root, "B", "footage");
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(folderA, "logo.png");
        (Project project, Scene scene, SourceImage image) = CreateProject(projectDir, [oldPath], sceneName: "Main");
        var nested = new Scene(64, 64, "Nested")
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, "Nested", "Nested.scene")),
        };
        project.Items.Add(nested);
        string oldKey = image.Source.Value!.Uri.AbsoluteUri;
        var fingerprint = new MediaFileFingerprint(4, "AA");
        scene.SetMediaFingerprints(new Dictionary<string, MediaFileFingerprint> { [oldKey] = fingerprint });
        nested.SetMediaFingerprints(new Dictionary<string, MediaFileFingerprint> { [oldKey] = fingerprint });
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);

        SharedMediaFolderRelocation.Relocate(project, previous, current);

        string newKey = UriHelper.CreateFromPath(Path.Combine(folderB, "logo.png")).AbsoluteUri;
        Assert.Multiple(() =>
        {
            Assert.That(image.Source.Value.Uri.AbsoluteUri, Is.EqualTo(newKey));
            Assert.That(scene.MediaFingerprints.Keys, Is.EqualTo(new[] { newKey }));
            Assert.That(scene.MediaFingerprints[newKey], Is.EqualTo(fingerprint));
            Assert.That(nested.MediaFingerprints.Keys, Is.EqualTo(new[] { newKey }));
            Assert.That(nested.MediaFingerprints[newKey], Is.EqualTo(fingerprint));
        });
    }

    [Test]
    public void Keeps_moving_the_folder_when_the_new_location_lacks_a_model()
    {
        string folderA = Directory.CreateDirectory(Path.Combine(_root, "A", "footage")).FullName;
        string folderB = Directory.CreateDirectory(Path.Combine(_root, "B", "footage")).FullName;
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string modelPath = Path.Combine(folderA, "model.obj");
        File.WriteAllText(modelPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        (Project project, Scene scene, SourceImage image) = CreateProject(
            projectDir,
            [Path.Combine(folderA, "logo.png")]
        );
        var source = new ModelSource();
        source.ReadFrom(UriHelper.CreateFromPath(modelPath));
        var model = new Model3D();
        model.Source.Value = source;
        var scene3D = new Scene3D();
        scene3D.Objects.Add(model);
        var modelElement = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, "Scene", "model.belm")),
        };
        modelElement.Objects.Add(scene3D);
        scene.Children.Insert(0, modelElement);
        var fingerprint = new MediaFileFingerprint(4, "AA");
        scene.SetMediaFingerprints(
            new Dictionary<string, MediaFileFingerprint>
            {
                [source.Uri.AbsoluteUri] = fingerprint,
                [image.Source.Value!.Uri.AbsoluteUri] = fingerprint,
            }
        );
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);

        IReadOnlyDictionary<string, string> moved = SharedMediaFolderRelocation.Relocate(project, previous, current);

        string newModel = UriHelper.CreateFromPath(Path.Combine(folderB, "model.obj")).AbsoluteUri;
        string newImage = UriHelper.CreateFromPath(Path.Combine(folderB, "logo.png")).AbsoluteUri;
        Assert.Multiple(() =>
        {
            Assert.That(source.Uri.AbsoluteUri, Is.EqualTo(newModel));
            Assert.That(image.Source.Value!.Uri.AbsoluteUri, Is.EqualTo(newImage));
            Assert.That(moved.Values, Is.EquivalentTo(new[] { newModel, newImage }));
            Assert.That(scene.MediaFingerprints.Keys, Is.EquivalentTo(new[] { newModel, newImage }));
        });
    }

    [Test]
    public void Leaves_no_undo_entry()
    {
        string folderA = Path.Combine(_root, "A", "footage");
        string folderB = Path.Combine(_root, "B", "footage");
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(folderA, "logo.png");
        (Project project, Scene scene, SourceImage image) = CreateProject(projectDir, [oldPath]);
        using var history = new HistoryHarness(scene);
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);

        SharedMediaFolderRelocation.Relocate(project, previous, current, history.History);

        Assert.Multiple(() =>
        {
            Assert.That(history.History.HasPendingOperations, Is.False);
            Assert.That(history.History.UndoCount, Is.EqualTo(0));
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(folderB, "logo.png")));
        });
    }

    [Test]
    public void A_second_run_changes_nothing()
    {
        string folderA = Path.Combine(_root, "A", "footage");
        string folderB = Path.Combine(_root, "B", "footage");
        string defaultRoot = Path.Combine(_root, "default");
        string projectDir = Path.Combine(_root, "project");
        string oldPath = Path.Combine(folderA, "logo.png");
        (Project project, Scene scene, SourceImage image) = CreateProject(projectDir, [oldPath]);
        var previous = new SharedMediaFolders([new("footage", folderA)], defaultRoot);
        var current = new SharedMediaFolders([new("footage", folderB)], defaultRoot);
        SharedMediaFolderRelocation.Relocate(project, previous, current);
        string moved = image.Source.Value!.Uri.LocalPath;
        scene.SetMediaFingerprints(
            new Dictionary<string, MediaFileFingerprint> { [image.Source.Value.Uri.AbsoluteUri] = new(4, "AA") }
        );
        string key = scene.MediaFingerprints.Keys.Single();

        IReadOnlyDictionary<string, string> first = SharedMediaFolderRelocation.Relocate(project, current, current);
        IReadOnlyDictionary<string, string> second = SharedMediaFolderRelocation.Relocate(project, previous, current);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Empty);
            Assert.That(second, Is.Empty);
            Assert.That(image.Source.Value.Uri.LocalPath, Is.EqualTo(moved));
            Assert.That(scene.MediaFingerprints.Keys, Is.EqualTo(new[] { key }));
        });
    }

    private static (Project Project, Scene Scene, SourceImage Image) CreateProject(
        string projectDir,
        string[] mediaPaths,
        string sceneName = "Scene"
    )
    {
        (Project project, Scene scene, SourceImage[] images) = CreateProjectCore(projectDir, mediaPaths, sceneName);
        return (project, scene, images.Single());
    }

    private static (Project Project, Scene Scene, SourceImage First, SourceImage Second) CreateProjectWithTwoImages(
        string projectDir,
        string first,
        string second
    )
    {
        (Project project, Scene scene, SourceImage[] images) = CreateProjectCore(projectDir, [first, second], "Scene");
        return (project, scene, images[0], images[1]);
    }

    private static (Project Project, Scene Scene, SourceImage[] Images) CreateProjectCore(
        string projectDir,
        string[] mediaPaths,
        string sceneName
    )
    {
        var project = new Project { Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, "Video.bep")) };
        var scene = new Scene(64, 64, sceneName)
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, sceneName, $"{sceneName}.scene")),
        };
        project.Items.Add(scene);
        SourceImage[] images =
        [
            .. mediaPaths.Select(path =>
            {
                var image = new SourceImage { Source = { Value = ImageSource.Open(path) } };
                var element = new Element
                {
                    Length = { Value = MediaTime.FromSeconds(1) },
                    Uri = UriHelper.CreateFromPath(Path.Combine(projectDir, sceneName, $"{Guid.NewGuid():N}.belm")),
                };
                element.Objects.Add(image);
                scene.Children.Add(element);
                return image;
            }),
        ];
        return (project, scene, images);
    }
}
