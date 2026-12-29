using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// The picked subjects of a background removal have no fields in the property panel. An agent sets them as it sets any other property.
[TestFixture]
public sealed class BackgroundRemovalPicksTests
{
    [Test]
    public void The_schema_says_what_the_clicks_are_measured_by()
    {
        TypeDescriptor removal = new SchemaGenerator(TypeRegistration.CreateLibraryService())
            .Generate(typeFilter: nameof(BackgroundRemoval), includeExamples: false)
            .Types.Single(type => type.Type == typeof(BackgroundRemoval).FullName);
        // What has no field in the panel is among the base fields.
        FieldDescriptor subjects = removal.BaseFields.Single(field => field.Name == nameof(BackgroundRemoval.Subjects));
        FieldDescriptor picks = removal.BaseFields.Single(field => field.Name == nameof(BackgroundRemoval.Picks));

        Assert.Multiple(() =>
        {
            Assert.That(subjects.EnumValues, Is.EqualTo(new[] { "All", "Picked" }));
            Assert.That(picks.UsageHint, Does.Contain("X and Y are fractions of the video's or image's own picture"));
        });
    }

    [Test]
    public void An_edit_sets_the_subjects_and_the_clicks()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                [nameof(Element.Start)] = "00:00:00",
                [nameof(Element.Length)] = "00:00:01",
                [nameof(Element.Objects)] = new JsonArray(new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                    [nameof(RectShape.FilterEffect)] = new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(BackgroundRemoval)),
                        [nameof(BackgroundRemoval.Subjects)] = "Picked",
                        [nameof(BackgroundRemoval.Picks)] = new JsonArray(
                            Pick(0, 0.25, 0.5, adds: true, subject: 0), Pick(12, 0.75, 0.25, adds: false, subject: 1)),
                    },
                }),
            }),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        EngineObject drawable = scene.Children.Single().Objects.Single();
        var removal = (BackgroundRemoval)((RectShape)drawable).FilterEffect.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(removal.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
            Assert.That(removal.Picks.Value, Is.EqualTo(new BackgroundRemovalPick[]
            {
                new(0, 0.25f, 0.5f, true, 0), new(12, 0.75f, 0.25f, false, 1),
            }));
        });
    }

    private static JsonObject Pick(int frame, double x, double y, bool adds, int subject)
        => new()
        {
            [nameof(BackgroundRemovalPick.Frame)] = frame,
            [nameof(BackgroundRemovalPick.X)] = x,
            [nameof(BackgroundRemovalPick.Y)] = y,
            [nameof(BackgroundRemovalPick.Adds)] = adds,
            [nameof(BackgroundRemovalPick.Subject)] = subject,
        };
}
