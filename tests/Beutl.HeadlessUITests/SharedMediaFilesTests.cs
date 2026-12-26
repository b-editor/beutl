using Avalonia.Headless.NUnit;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SharedMediaFilesTests
{
    // A model whose material library and texture sit beside it: another computer needs all three files.
    [AvaloniaTest]
    public void Collect_lists_the_files_a_model_reads_with_the_model()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-files-model-").FullName;
        try
        {
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            File.WriteAllBytes(Path.Combine(footage, "texture.png"), SharedMediaFolderCloneTestSupport.Png);
            File.WriteAllText(Path.Combine(footage, "material.mtl"), "newmtl Surface\nmap_Kd texture.png\n");
            string model = Path.Combine(footage, "model.obj");
            File.WriteAllText(model, "mtllib material.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Surface\nf 1 2 3\n");
            var scene = new Scene(640, 480, "model");
            SharedMediaFolderCloneTestSupport.AddModelElement(scene, model);
            var project = new Project
            {
                Items = { scene },
                SharedMediaFolders = new SharedMediaFolders(
                    [new KeyValuePair<string, string>("footage", footage)],
                    Path.Combine(work, "Beutl Media")
                ),
            };

            IReadOnlyList<SharedMediaFileGroup> groups = SharedMediaFiles.Collect(project);

            Assert.That(groups, Has.Count.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(groups[0].Name, Is.EqualTo("footage"));
                Assert.That(
                    groups[0].Files.Select(Path.GetFileName),
                    Is.EquivalentTo(new[] { "model.obj", "material.mtl", "texture.png" })
                );
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}
