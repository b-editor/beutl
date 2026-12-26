using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Schema;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Rendering;

// A recipe for one effect is there to show what the effect does.
[TestFixture]
public sealed class EffectRecipePictureTests
{
    private static readonly PixelSize s_frame = new(320, 240);

    // The recipes that leave a still, plain shape as it was, with the reason.
    private static readonly Dictionary<Type, string> s_leaveAShape = new()
    {
        [typeof(CSharpScriptEffect)] = "Its script is a scaffold that records nothing.",
        [typeof(DepthMask)] = "It masks by depth, which a flat shape has none of.",
        [typeof(GLSLScriptEffect)] = "Its script is a pass-through scaffold.",
        [typeof(LayerEffect)] = "It only gathers its targets into one, which a single shape already is.",
        [typeof(MotionBlur)] = "It blurs what moves, and the shape stands still.",
        [typeof(NodeGraphFilterEffect)] = "It draws the graph a user builds.",
        [typeof(PartsSplitEffect)] = "A plain shape is one part, which it leaves as it was.",
        [typeof(SKSLScriptEffect)] = "Its script is a pass-through scaffold.",
        [typeof(SteppedMotion)] = "It holds the time of what moves, and the shape stands still.",
        [typeof(TextOnPathEffect)] = "It moves text only.",
        [typeof(LutEffect)] = "It needs a table file.",
    };

    private static IEnumerable<TestCaseData> Recipes()
    {
        using var library = TypeRegistration.CreateLibraryService();
        return new SchemaGenerator(library)
            .ListEffectRecipes()
            .Where(recipe => recipe.Name.StartsWith("effect-", StringComparison.Ordinal))
            .Select(recipe => new TestCaseData(recipe.Name).SetArgDisplayNames(recipe.Name))
            .ToArray();
    }

    [TestCaseSource(nameof(Recipes))]
    public void A_single_effect_recipe_changes_the_picture_of_a_plain_shape(string name)
    {
        TestGpu.RequireAnyDevice();
        using var library = TypeRegistration.CreateLibraryService();
        JsonObject patch = new SchemaGenerator(library).GetEffectRecipe(name).Patch;
        var json = (JsonObject)patch["Elements"]![0]!["Objects"]![0]!["FilterEffect"]!;
        var group = (FilterEffectGroup)CoreSerializer.DeserializeFromJsonObject(json, typeof(FilterEffectGroup));
        if (group.Children.Count == 1 && s_leaveAShape.TryGetValue(group.Children[0].GetType(), out string? reason))
            Assert.Ignore(reason);

        // How far a shake moves the shape is worked out from its Id, which is new in each run. About one in thirty hardly moves it at the
        // time of the picture.
        foreach (ShakeEffect shake in group.Children.OfType<ShakeEffect>())
            shake.Id.Value = new Guid("00000001-0000-0000-0000-000000000000");

        byte[] plain = Render(null);
        byte[] filtered = Render(group);

        int changed = 0;
        for (int i = 0; i < plain.Length; i += 4)
        {
            if (
                Math.Abs(plain[i] - filtered[i]) > 2
                || Math.Abs(plain[i + 1] - filtered[i + 1]) > 2
                || Math.Abs(plain[i + 2] - filtered[i + 2]) > 2
                || Math.Abs(plain[i + 3] - filtered[i + 3]) > 2
            )
            {
                changed++;
            }
        }

        Assert.That(
            changed,
            Is.GreaterThan(20),
            "The recipe leaves the shape as it was. Give the effect sample values that show it, or list it in "
                + "s_leaveAShape with the reason."
        );
    }

    // The frame's pixels, with a shape on whole pixels in the middle so that resampling alone changes nothing.
    // Colors that cycle across it, pure white and green among them, give a warp, a key or a filter something to show.
    private static byte[] Render(FilterEffect? effect) =>
        RenderThread.Dispatcher.Invoke(() =>
        {
            var fill = new LinearGradientBrush
            {
                StartPoint = { Value = new RelativePoint(0, 0, RelativeUnit.Relative) },
                EndPoint = { Value = new RelativePoint(1, 1, RelativeUnit.Relative) },
            };
            Color[] bands =
            [
                Color.Parse("#ffffffff"),
                Color.Parse("#ff00ff00"),
                Color.Parse("#ffdc5028"),
                Color.Parse("#a01e78e6"),
            ];
            // Smooth runs for a sort to reorder, and hard steps for an edge to be found at.
            for (int i = 0; i < 12; i++)
            {
                fill.GradientStops.Add(new GradientStop(bands[i % bands.Length], i / 12f));
                fill.GradientStops.Add(new GradientStop(bands[(i + 1) % bands.Length], (i + 0.75f) / 12f));
            }

            var shape = new RectShape
            {
                Width = { Value = 100 },
                Height = { Value = 60 },
                Fill = { Value = fill },
            };
            if (effect is not null)
                shape.FilterEffect.Value = effect;

            using var resource = (EngineObject.Resource)shape.ToResource(CompositionContext.Default);
            using var renderer = new Renderer(s_frame.Width, s_frame.Height, RenderIntent.Delivery);
            renderer.Render(
                new CompositionFrame([resource], new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), s_frame, null)
            );
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap bytes = snapshot.Convert(BitmapColorType.Bgra8888);
            return bytes.GetPixelSpan().ToArray();
        });
}
