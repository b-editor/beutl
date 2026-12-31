using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine;

public class TextSpacingTests
{
    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    [Test]
    public void LetterSpacing_IsAPercentageOfTheSizeOfTheLetters()
    {
        TextBlock block = Create("今日<size=50>は</size><cspace=8>東京</cspace><cspace=20%>で</cspace>");
        block.LetterSpacing.Value = 10;
        using TextBlock.Resource text = block.ToResource(Context());

        Assert.That(text.GetTextElements().Select(element => (element.Text, element.Spacing)),
            Is.EqualTo(new[] { ("今日", 10f), ("は", 5f), ("東京", 8f), ("で", 20f) }));
    }

    [Test]
    public void SpacingInPixels_IsReadAsAPercentageOfTheSize()
    {
        TextBlock block = Create("見出し", size: 220);
        block.LetterSpacing.SetKeyFrameAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { Value = { Value = 22 } },
                new KeyFrame<float> { Value = { Value = -11 }, KeyTime = { Value = MediaTime.FromSeconds(1) } },
            },
        });

        TextBlock read = Read(InPixels(CoreSerializer.SerializeToJsonObject(block), -6));
        JsonObject saved = CoreSerializer.SerializeToJsonObject(read);

        Assert.Multiple(() =>
        {
            Assert.That(read.LetterSpacing.Value, Is.EqualTo(-6 / 2.2f).Within(1e-4));
            Assert.That(KeyValues(read), Is.EqualTo(new[] { 10f, -5f }).Within(1e-4));
            Assert.That(saved.ContainsKey("Spacing"), Is.False);
            Assert.That(saved["Animations"]!.AsObject().Select(item => item.Key), Is.EqualTo(new[] { "LetterSpacing" }));
            Assert.That(KeyValues(Read(saved)), Is.EqualTo(KeyValues(read)), "What was read once is not converted again.");
        });

        static float[] KeyValues(TextBlock text)
            => [.. text.LetterSpacing.GetKeyFrameAnimation()!.KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value)];
    }

    // A text that comes in, and one that also goes out again.
    [TestCase(0, 50)]
    [TestCase(300, 50)]
    [TestCase(0, 50, 50, 0)]
    public void SpacingInPixels_OfAnAnimatedSizeFollowsTheOneThatItStaysAt(params float[] sizes)
    {
        TextBlock block = Create("見出し", size: 72);
        var animation = new KeyFrameAnimation<float>();
        for (int i = 0; i < sizes.Length; i++)
            animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = sizes[i] }, KeyTime = { Value = MediaTime.FromSeconds(i) } });
        block.Size.SetKeyFrameAnimation(animation);

        Assert.That(Read(InPixels(CoreSerializer.SerializeToJsonObject(block), 5)).LetterSpacing.Value, Is.EqualTo(10).Within(1e-4));
    }

    [Test]
    public void ANodeKeepsThePortOfAPropertyThatWasRenamed()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(new TextNode());
        JsonObject port = json["Items"]!.AsArray().Select(item => item!.AsObject()).Single(item => (string?)item["Name"] == "LetterSpacing");
        var id = Guid.NewGuid();
        port["Name"] = "Spacing";
        port["Id"] = id.ToString();

        var read = (TextNode)CoreSerializer.DeserializeFromJsonObject(json, typeof(TextNode));

        // What is connected to the port refers to its ID.
        INodeMember member = read.Items.Single(item => item.Id.Value == id);
        Assert.That(member.Name.Value, Is.EqualTo("LetterSpacing"));
        Assert.That(member.Property!.GetEngineProperty(), Is.SameAs(read.Object.Value.LetterSpacing));
    }

    // A port read into a node in use, by its Id, keeps its name when the entry holds the former one (#6720).
    [Test]
    public void ALivePortKeepsItsNameWhenReadUnderTheFormerName()
    {
        var node = new TextNode();
        INodeMember port = node.Items.Single(item => item.Name.Value == "LetterSpacing");
        JsonObject entry = CoreSerializer.SerializeToJsonObject(port);
        entry["Name"] = "Spacing";

        CoreSerializer.PopulateFromJsonObject(node, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(port.Name.Value, Is.EqualTo("LetterSpacing"));
    }

    [Test]
    public void LineSpacing_ChangesTheDistanceBetweenLinesOnly([Values] WritingMode mode)
    {
        using TextBlock.Resource natural = Create("今日は\n東京で\n紹介", mode: mode).ToResource(Context());
        using TextBlock.Resource tight = Create("今日は\n東京で\n紹介", lineSpacing: 80, mode: mode).ToResource(Context());
        using TextBlock.Resource single = Create("今日は", lineSpacing: 300, mode: mode).ToResource(Context());
        float line = natural.GetLayout().Lines[0].Extent.Height;

        Assert.Multiple(() =>
        {
            Assert.That(line, Is.GreaterThan(100));
            Assert.That(Distances(natural), Is.EqualTo(new[] { line, line }).Within(0.01));
            Assert.That(Distances(tight), Is.EqualTo(new[] { line * 0.8f, line * 0.8f }).Within(0.01));
            Assert.That(Across(natural), Is.EqualTo(line * 3).Within(0.01));
            Assert.That(Across(tight), Is.EqualTo(line * 2.6f).Within(0.01));
            Assert.That(Across(single), Is.EqualTo(line).Within(0.01));
            Assert.That(tight.GetLayout().Lines[0].Position, Is.EqualTo(natural.GetLayout().Lines[0].Position));
        });
    }

    [Test]
    public void LinesOnTopOfEachOther_StayWithinTheText()
    {
        // The second line is so large that it begins above the first one.
        using TextBlock.Resource text = Create("<size=40>今日は</size>\n東京で", lineSpacing: 20).ToResource(Context());
        TextLineLayout layout = text.GetLayout();

        Assert.Multiple(() =>
        {
            Assert.That(layout.Lines.Select(line => line.Position - line.Extent.Before).Min(), Is.EqualTo(0).Within(0.01));
            Assert.That(layout.Lines.Select(line => line.Position - line.Extent.Before + line.Extent.Height).Max(),
                Is.EqualTo(layout.Size.Height).Within(0.01));
        });
    }

    [Test]
    public void ShrinkToBox_CountsTheLineSpacing()
    {
        Assert.That(SizeWith(70), Is.GreaterThan(SizeWith(100)));
        Assert.That(SizeWith(100), Is.GreaterThan(SizeWith(150)));

        static float SizeWith(float lineSpacing)
        {
            TextBlock block = Create("今日は東京で開かれた新製品の発表会から、気になった機能を紹介します。", lineSpacing: lineSpacing);
            block.Wrapping.Value = TextWrapping.ShrinkToBox;
            (block.BoxWidth.Value, block.BoxHeight.Value) = (1000, 300);
            using TextBlock.Resource text = block.ToResource(Context());
            Assert.That(text.GetLayout().Size.Height, Is.LessThanOrEqualTo(301).And.GreaterThan(200));
            return text.GetTextElements()[0].Size;
        }
    }

    [Test]
    public void AChangedLineSpacing_KeepsTheShapedText()
    {
        TextBlock block = Create("今日は\n東京で", mode: WritingMode.VerticalRl);
        using TextBlock.Resource text = block.ToResource(Context());
        TextLineLayout layout = text.GetLayout();
        TextPartLayout parts = text.GetTextPartLayout();
        float before = Across(text);

        block.LineSpacing.Value = 150;
        bool changed = false;
        text.Reconcile(block, Context(), ref changed);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(Across(text), Is.EqualTo(before * 1.25f).Within(0.01));
            Assert.That(text.GetLayout(), Is.SameAs(layout));
            Assert.That(text.GetTextPartLayout(), Is.Not.SameAs(parts));
        });
    }

    internal static TextBlock Create(string text, float size = 100, float lineSpacing = 100, WritingMode mode = WritingMode.HorizontalTb) => new()
    {
        Text = { Value = text },
        FontFamily = { Value = new FontFamily("Noto Sans JP") },
        Size = { Value = size },
        LineSpacing = { Value = lineSpacing },
        WritingMode = { Value = mode },
    };

    internal static CompositionContext Context() => new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    internal static float[] Distances(TextBlock.Resource text)
        => [.. text.GetLayout().Lines.Zip(text.GetLayout().Lines.Skip(1), (previous, next) => next.Position - previous.Position)];

    internal static float Across(TextBlock.Resource text)
        => text.WritingMode == WritingMode.VerticalRl ? text.GetLayout().Size.Width : text.GetLayout().Size.Height;

    private static TextBlock Read(JsonObject json)
        => (TextBlock)CoreSerializer.DeserializeFromJsonObject(json.DeepClone().AsObject(), typeof(TextBlock));

    // What preview.24 and earlier wrote.
    private static JsonObject InPixels(JsonObject json, float spacing)
    {
        Assert.That(json.Remove("LetterSpacing"), Is.True);
        json["Spacing"] = spacing;
        JsonObject animations = json["Animations"]!.AsObject();
        if (animations.Remove("LetterSpacing", out JsonNode? animation)) animations["Spacing"] = animation;
        return json;
    }
}
