using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Schema;

/// <summary>What an agent can learn about an HTML clip and the variables it hands to its page through get_schema.</summary>
[TestFixture]
public sealed class HtmlClipSchemaTests
{
    private static readonly Type[] s_variableTypes =
    [
        typeof(HtmlTextVariable),
        typeof(HtmlNumberVariable),
        typeof(HtmlColorVariable),
        typeof(HtmlBooleanVariable),
    ];

    private LibraryService _library = null!;
    private QueryTools _query = null!;

    [SetUp]
    public void SetUp()
    {
        _library = TypeRegistration.CreateLibraryService();
        _query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);
    }

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void The_schema_describes_the_clip_and_the_four_variable_types_that_its_hint_names()
    {
        string typeNames = string.Join(',', s_variableTypes.Prepend(typeof(HtmlClip)).Select(type => type.Name));
        var result = _query.GetSchema(type: typeNames, includeExamples: false);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CapabilitySchema schema = result.Value!;
        TypeDescriptor clip = schema.Types.Single(type => type.Type == typeof(HtmlClip).FullName);
        PropertyDescriptor variables = clip.Properties.Single(property => property.Name == nameof(HtmlClip.Variables));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(schema.UnmatchedTypes, Is.Null.Or.Empty);
            Assert.That(variables.ElementType, Is.EqualTo(typeof(HtmlVariable).FullName));
            Assert.That(variables.ConcreteTypes, Is.EquivalentTo(s_variableTypes.Select(type => type.Name)));
            // The hint names the types an agent is to ask for.
            Assert.That(
                variables.UsageHint,
                Does.Contain(nameof(HtmlTextVariable))
                    .And.Contain(nameof(HtmlNumberVariable))
                    .And.Contain(nameof(HtmlColorVariable))
                    .And.Contain(nameof(HtmlBooleanVariable))
            );
            foreach (Type variableType in s_variableTypes)
            {
                TypeDescriptor variable = schema.Types.Single(type => type.Type == variableType.FullName);
                // A page reads a variable by its name, so the schema must offer it, as a base field or a property.
                Assert.That(
                    variable
                        .BaseFields.Select(field => field.Name)
                        .Concat(variable.Properties.Select(property => property.Name)),
                    Does.Contain(nameof(HtmlVariable.Name))
                );
                PropertyDescriptor value = variable.Properties.Single(property =>
                    property.Name == nameof(HtmlNumberVariable.Value)
                );
                Assert.That(value.SupportsExpression, Is.True, variableType.Name);
                Assert.That(value.Animatable, Is.True, variableType.Name);
            }
        }
    }

    [Test]
    public void The_clip_id_says_which_clip_of_a_composition_the_clip_draws()
    {
        var result = _query.GetSchema(type: nameof(HtmlClip), includeExamples: false);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        TypeDescriptor clip = result.Value!.Types.Single(type => type.Type == typeof(HtmlClip).FullName);
        PropertyDescriptor clipId = clip.Properties.Single(property => property.Name == nameof(HtmlClip.ClipId));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                clipId.UsageHint,
                Does.Contain("data-start")
                    .And.Contain("time of the scene")
                    .And.Contain("empty string")
                    .And.Contain("data-track-index")
                    .And.Contain("reload_from_disk")
            );
            Assert.That(clipId.Animatable, Is.False);
        }
    }

    [Test]
    public void The_hints_say_what_a_person_can_do_with_the_clips_of_a_composition_and_which_declarations_are_applied()
    {
        var result = _query.GetSchema(type: nameof(HtmlClip), includeExamples: false);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        TypeDescriptor clip = result.Value!.Types.Single(type => type.Type == typeof(HtmlClip).FullName);
        PropertyDescriptor clipId = clip.Properties.Single(property => property.Name == nameof(HtmlClip.ClipId));
        PropertyDescriptor source = clip.Properties.Single(property => property.Name == nameof(HtmlClip.Source));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                clipId.UsageHint,
                Does.Contain("a page, which is one Element")
                    .And.Contain("Element of its own that a person can move, trim and restack on the timeline")
            );
            Assert.That(source.UsageHint, Does.Contain("timed clips").And.Contain("a variable for each declaration"));
            Assert.That(source.UsageHint, Does.Not.Contain("only applied by the editor"));
        }
    }

    [TestCase(typeof(HtmlTextVariable))]
    [TestCase(typeof(HtmlNumberVariable))]
    [TestCase(typeof(HtmlColorVariable))]
    [TestCase(typeof(HtmlBooleanVariable))]
    public void Each_variable_type_is_found_by_its_name(Type variableType)
    {
        var result = _query.GetSchema(type: variableType.Name, includeExamples: false);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Value!.Types.Select(type => type.Type), Is.EqualTo(new[] { variableType.FullName }));
            Assert.That(result.Value.UnmatchedTypes, Is.Null.Or.Empty);
        }
    }
}
