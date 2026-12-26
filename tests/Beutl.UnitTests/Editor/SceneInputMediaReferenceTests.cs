using Beutl.Editor;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class SceneInputMediaReferenceTests
{
    private static readonly string s_mediaDir = Path.Combine(Path.GetTempPath(), "beutl-input-media-references");

    [Test]
    public void An_input_holds_media_with_no_element_and_keeps_it_between_queries()
    {
        var scene = new Scene();
        scene.Children.Add(
            ElementWith(new SourceVideo { Source = { Value = Open<VideoSource>(MediaUri("clip.mp4")) } })
        );
        ImageSource inputImage = Open<ImageSource>(MediaUri("input.png"));
        SceneInput input = AddImageInput(scene, "Image", inputImage);
        var index = new MediaReferenceIndex(scene);
        using var observer = Observe(scene, index);

        IReadOnlyList<MediaReference> references = index.GetReferences();
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("input.png"), MediaUri("clip.mp4") }));
            Assert.That(references.Single(item => ReferenceEquals(item.Value, inputImage)).Element, Is.Null);
            Assert.That(index.ScannedInputs, Is.EqualTo(1));
            Assert.That(index.ScannedElements, Is.EqualTo(1));
        });

        ((SourceVideo)scene.Children[0].Objects[0]).Source.Value = Open<VideoSource>(MediaUri("edited.mp4"));
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("input.png"), MediaUri("edited.mp4") }));
            Assert.That(index.ScannedInputs, Is.EqualTo(1), "An element edit keeps the input's values.");
            Assert.That(index.ScannedElements, Is.EqualTo(2));
        });

        ((SourceImage)input.Holder.Value!).Source.Value = Open<ImageSource>(MediaUri("changed.png"));
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("changed.png"), MediaUri("edited.mp4") }));
            Assert.That(index.ScannedInputs, Is.EqualTo(2), "An edit outside the elements scans the inputs again.");
            Assert.That(index.ScannedElements, Is.EqualTo(2));
        });

        ((SourceImage)input.Holder.Value!).Source.Value!.ReadFrom(MediaUri("relinked.png"));
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("relinked.png"), MediaUri("edited.mp4") }));
            Assert.That(index.ScannedInputs, Is.EqualTo(2), "A source relinked in place needs no walk.");
            Assert.That(index.ScannedElements, Is.EqualTo(2));
        });
    }

    [Test]
    public void Added_and_removed_inputs_are_scanned_and_dropped()
    {
        var scene = new Scene();
        SceneInput first = AddImageInput(scene, "First", Open<ImageSource>(MediaUri("first.png")));
        var index = new MediaReferenceIndex(scene);
        using var observer = Observe(scene, index);
        Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("first.png") }));

        SceneInput second = AddImageInput(scene, "Second", Open<ImageSource>(MediaUri("second.png")));
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("first.png"), MediaUri("second.png") }));
            Assert.That(index.ScannedInputs, Is.EqualTo(3));
        });

        scene.Inputs.Remove(first);
        Assert.Multiple(() =>
        {
            Assert.That(Files(index), Is.EqualTo(new[] { MediaUri("second.png") }));
            Assert.That(index.ScannedInputs, Is.EqualTo(4));
            Assert.That(scene.Inputs.Single(), Is.SameAs(second));
        });
    }

    private static SceneInput AddImageInput(Scene scene, string name, ImageSource image)
    {
        var holder = new SourceImage { Source = { Value = image } };
        var input = new SceneInput { Name = { Value = name } };
        input.PropertyNames.Add(nameof(SourceImage.Source));
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    private static CoreObjectOperationObserver Observe(Scene scene, MediaReferenceIndex index)
    {
        var observer = new CoreObjectOperationObserver(null, scene, new OperationSequenceGenerator());
        observer.Operations.Subscribe(index.Invalidate);
        return observer;
    }

    private static Uri[] Files(MediaReferenceIndex index) => MissingMediaService.GetFileUris(index.GetReferences());

    private static Element ElementWith(EngineObject obj)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(obj);
        return element;
    }

    private static Uri MediaUri(string file) => new(Path.Combine(s_mediaDir, file));

    private static T Open<T>(Uri uri)
        where T : IFileSource, new()
    {
        var source = new T();
        source.ReadFrom(uri);
        return source;
    }
}
