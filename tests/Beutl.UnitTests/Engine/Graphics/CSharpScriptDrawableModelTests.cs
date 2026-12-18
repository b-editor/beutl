using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class CSharpScriptDrawableModelTests
{
    [Test]
    public void MeasureUsesTheAvailableSizeForEachZeroDimension()
    {
        var drawable = new CSharpScriptDrawable();
        var frame = new Size(320, 180);
        using var automatic = (CSharpScriptDrawable.Resource)drawable.ToResource(CompositionContext.Default);
        Assert.That(automatic.Measure(frame), Is.EqualTo(frame));

        drawable.Width.Value = 120;
        using var mixed = (CSharpScriptDrawable.Resource)drawable.ToResource(CompositionContext.Default);
        Assert.That(mixed.Measure(frame), Is.EqualTo(new Size(120, 180)));

        drawable.Height.Value = 30;
        using var explicitSize = (CSharpScriptDrawable.Resource)drawable.ToResource(CompositionContext.Default);
        Assert.That(explicitSize.Measure(frame), Is.EqualTo(new Size(120, 30)));
    }

    [Test]
    public void SerializationRoundTripKeepsNamesValuesAndKeyframes()
    {
        var drawable = new CSharpScriptDrawable { Script = { Value = "Canvas.LineWidth = Number(\"weight\");" } };
        var number = new NumberScriptParameter { Name = { Value = "weight" } };
        number.Value.SetKeyFrameAnimation(TestAnimations.Linear(2f, 6f, MediaTime.FromSeconds(1)));
        drawable.Parameters.Add(number);
        drawable.Parameters.Add(new ColorScriptParameter { Name = { Value = "ink" }, Value = { Value = Colors.Coral } });
        drawable.Parameters.Add(new PointScriptParameter { Name = { Value = "origin" }, Value = { Value = new Point(4, 8) } });
        drawable.Parameters.Add(new BooleanScriptParameter { Name = { Value = "enabled" }, Value = { Value = true } });
        drawable.Parameters.Add(new TextScriptParameter { Name = { Value = "title" }, Value = { Value = "Station" } });
        var image = new ImageSource();
        image.ReadFrom(new Uri(Path.Combine(Path.GetTempPath(), "map.png")));
        drawable.Parameters.Add(new ImageScriptParameter { Name = { Value = "map" }, Value = { Value = image } });

        JsonObject json = CoreSerializer.SerializeToJsonObject(drawable);
        var restored = (CSharpScriptDrawable)CoreSerializer.DeserializeFromJsonObject(json, typeof(CSharpScriptDrawable));
        var restoredNumber = (NumberScriptParameter)restored.Parameters[0];
        var animation = (KeyFrameAnimation<float>)restoredNumber.Value.GetKeyFrameAnimation()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(restored), json), Is.True);
            Assert.That(restored.Script.Value, Is.EqualTo(drawable.Script.Value));
            Assert.That(restored.Parameters.Select(p => p.GetType()), Is.EqualTo(drawable.Parameters.Select(p => p.GetType())));
            Assert.That(restored.Parameters.Select(p => p.Name.Value), Is.EqualTo(new[] { "weight", "ink", "origin", "enabled", "title", "map" }));
            Assert.That(animation.KeyFrames.Select(key => key.KeyTime.Value), Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(1) }));
            Assert.That(animation.KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value), Is.EqualTo(new[] { 2f, 6f }));
            Assert.That(((ColorScriptParameter)restored.Parameters[1]).Value.Value, Is.EqualTo(Colors.Coral));
            Assert.That(((PointScriptParameter)restored.Parameters[2]).Value.Value, Is.EqualTo(new Point(4, 8)));
            Assert.That(((BooleanScriptParameter)restored.Parameters[3]).Value.Value, Is.True);
            Assert.That(((TextScriptParameter)restored.Parameters[4]).Value.Value, Is.EqualTo("Station"));
            Assert.That(((ImageScriptParameter)restored.Parameters[5]).Value.Value!.Uri, Is.EqualTo(image.Uri));
        }
    }
}
