using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class SceneInputHistoryTests
{
    [Test]
    public void Adding_removing_and_moving_an_input_are_undone_and_redone()
    {
        using var harness = new SceneHistoryHarness("scene-input-history");

        SceneInput first = AddInput(harness.Scene, "first", out _);
        harness.History.Commit("Add first");
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(harness.Scene.Inputs, Is.Empty);
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(harness.Scene.Inputs.Single(), Is.SameAs(first));

        SceneInput second = AddInput(harness.Scene, "second", out _);
        harness.History.Commit("Add second");
        harness.Scene.Inputs.Move(1, 0);
        harness.History.Commit("Move second");
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { second, first }));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { first, second }));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { second, first }));

        harness.Scene.Inputs.Remove(first);
        harness.History.Commit("Remove first");
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { second }));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { second, first }));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(harness.Scene.Inputs, Is.EqualTo(new[] { second }));
    }

    [Test]
    public void Renaming_an_input_and_changing_its_value_are_undone_and_redone()
    {
        using var harness = new SceneHistoryHarness("scene-input-history");
        SceneInput input = AddInput(harness.Scene, "name", out RectShape holder);
        holder.Width.Value = 10;
        harness.History.Commit("Setup");

        input.Name.Value = "renamed";
        harness.History.Commit("Rename");
        Assert.That(input.Name.Value, Is.EqualTo("renamed"));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(input.Name.Value, Is.EqualTo("name"));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(input.Name.Value, Is.EqualTo("renamed"));

        holder.Width.Value = 42;
        harness.History.Commit("Value");
        Assert.That(holder.Width.Value, Is.EqualTo(42));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(holder.Width.Value, Is.EqualTo(10));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(holder.Width.Value, Is.EqualTo(42));
    }

    [Test]
    public void Adding_and_moving_a_keyframe_of_an_input_are_undone_and_redone()
    {
        using var harness = new SceneHistoryHarness("scene-input-history");
        AddInput(harness.Scene, "keyframes", out RectShape holder);
        holder.Width.Value = 10;
        harness.History.Commit("Setup");
        var animation = new KeyFrameAnimation<float>();
        holder.Width.SetKeyFrameAnimation(animation);
        harness.History.Commit("Set animation");

        var first = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 20 },
        };
        animation.KeyFrames.Add(first);
        harness.History.Commit("Add keyframe");
        Assert.That(animation.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(animation.KeyFrames, Is.Empty);
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(animation.KeyFrames.Single(), Is.SameAs(first));

        var second = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(3) },
            Value = { Value = 40 },
        };
        animation.KeyFrames.Add(second);
        harness.History.Commit("Add second keyframe");
        first.KeyTime.Value = MediaTime.FromSeconds(4);
        harness.History.Commit("Move keyframe");
        Assert.That(animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { second, first }));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(first.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { first, second }));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(first.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        Assert.That(animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { second, first }));
    }

    private static SceneInput AddInput(Scene scene, string name, out RectShape holder)
    {
        holder = new RectShape();
        var input = new SceneInput { Name = { Value = name } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }
}
