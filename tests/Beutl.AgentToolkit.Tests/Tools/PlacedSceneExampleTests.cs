using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

// The examples for a scene that is placed several times, in the order in which an agent uses them on project files.
[TestFixture]
public sealed class PlacedSceneExampleTests
{
    [Test]
    public async Task The_examples_make_a_card_and_place_it_with_values_of_its_own()
    {
        using var library = TypeRegistration.CreateLibraryService();
        var generator = new SchemaGenerator(library);
        string root = TestWorkspace.CreateDirectory();
        string path = Path.Combine(root, "cards.bep");
        var manager = new AgentSessionManager();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools sessions = TestSessions.CreateSessionTools(source, manager);
        var edits = new EditTools(manager);

        await sessions.CreateProject(path, 1280, 720, 30, "00:00:06");
        AddSceneResponse card = Value(await sessions.AddScene(manager.CurrentSession!.SessionId, 1280, 720, "0", "00:00:03", "Name card"));
        ApplyEditResponse made = Apply("insert-scene-inputs", ("<new GUID for the name>", Guid.NewGuid().ToString()), ("<new GUID for the color>", Guid.NewGuid().ToString()));
        string[] inputs = [.. ((Scene)manager.CurrentSession!.Root).Inputs.Select(input => input.Id.Value.ToString())];
        Assert.That(made.CreatedIds.Select(created => created.Id), Is.SupersetOf(inputs));

        // The way back to the first scene that the skill names.
        Value(sessions.SaveProject());
        Value(await sessions.OpenProject(path));
        Apply("place-scene-with-input-values", ("<Id of the card's scene>", card.SceneId), ("<Id of the input Name>", inputs[0]), ("<Id of the input Band color>", inputs[1]));

        var outer = (Scene)manager.CurrentSession!.Root;
        SceneDrawable[] placed = [.. outer.Children.Select(element => (SceneDrawable)element.Objects.Single())];
        Assert.Multiple(() =>
        {
            Assert.That(outer.Id.Value.ToString(), Is.Not.EqualTo(card.SceneId));
            Assert.That(placed.Select(drawable => drawable.InputValues.Count), Is.EqualTo(new[] { 0, 2 }));
            Assert.That(((TextBlock)placed[1].InputValues[0].Holder.Value!).Text.Value, Is.EqualTo("Ken Sato"));
        });
        Assert.That(await ColorAt(1), Is.EqualTo(new SKColor(0x25, 0x63, 0xeb)));
        Assert.That(await ColorAt(4), Is.EqualTo(new SKColor(0xe0, 0x68, 0x3a)));

        ApplyEditResponse Apply(string name, params (string Placeholder, string Value)[] values)
        {
            string patch = generator.GenerateExamples(nameFilter: name).Single().Patch.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            foreach ((string placeholder, string value) in values)
            {
                Assert.That(patch, Does.Contain(placeholder));
                patch = patch.Replace(placeholder, value);
            }

            Assert.That(patch, Does.Not.Contain("<"));
            return Value(edits.ApplyEdit(patch: JsonNode.Parse(patch)!.AsObject(), schemaVersion: SchemaVersion.Current));
        }

        // Of the band, left of the name.
        async Task<SKColor> ColorAt(double seconds)
        {
            string output = Path.Combine(root, $"{seconds}.png");
            var rendered = await TestRenderTools.Create(manager).RenderStill(output, timeSeconds: seconds);
            Assert.That(rendered.IsError, Is.Not.True);
            using SKBitmap bitmap = SKBitmap.Decode(output);
            return bitmap.GetPixel(bitmap.Width / 2 - 310, bitmap.Height / 2);
        }
    }

    private static T Value<T>(ToolResult<T> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }
}
