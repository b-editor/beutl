using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Tools;

// What measure_object_bounds says about the lines of a text.
public sealed class TextLayoutTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void The_lines_of_a_text_are_those_that_are_drawn()
    {
        ObjectBoundsMeasurement plain = Measure("One two three four", TextWrapping.None);
        ObjectBoundsMeasurement wrapped = Measure("One two three four", TextWrapping.Wrap);
        ObjectBoundsMeasurement shrunk = Measure("One two three four", TextWrapping.ShrinkToLines);

        Assert.Multiple(() =>
        {
            Assert.That(plain.TextLayout!.Lines, Is.EqualTo(new[] { "One two three four" }));
            Assert.That(plain.TextLayout.FontSize, Is.EqualTo(100));
            Assert.That(wrapped.TextLayout!.Lines, Is.EqualTo(new[] { "One two", "three four" }));
            Assert.That(wrapped.TextLayout.FontSize, Is.EqualTo(100));
            Assert.That(shrunk.TextLayout!.Lines, Has.Count.EqualTo(1));
            Assert.That(shrunk.TextLayout.FontSize, Is.LessThan(100).And.GreaterThan(50));
            Assert.That(shrunk.TransformedBounds.Width, Is.LessThanOrEqualTo(500));
        });
    }

    [Test]
    public void Text_that_may_not_be_split_can_be_longer_than_the_box()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Measure("One two three", TextWrapping.Wrap).TextLayout!.OverflowsBox, Is.False);
            Assert.That(Measure("<single-line>One two three four</single-line>", TextWrapping.Wrap).TextLayout!.OverflowsBox, Is.True);
        });
    }

    private ObjectBoundsMeasurement Measure(string content, TextWrapping wrapping)
    {
        var text = new TextBlock
        {
            Text = { Value = content },
            Size = { Value = 100 },
            Wrapping = { Value = wrapping },
            BoxWidth = { Value = 500 },
            MaxLines = { Value = 1 },
        };
        Scene scene = TestWorkspace.CreateScene();
        TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(1)).AddObject(text);
        using var session = new AgentToolkitTestSession(scene);
        var tools = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);
        var result = tools.MeasureObjectBounds(objectId: text.Id.Value.ToString(), timeSeconds: 0);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!.Objects.Single();
    }
}
