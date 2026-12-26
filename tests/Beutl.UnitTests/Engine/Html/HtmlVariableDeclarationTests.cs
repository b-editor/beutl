using System.Text.Json;
using Beutl.Media.Html;

namespace Beutl.UnitTests.Engine.Html;

[TestFixture]
public sealed class HtmlVariableDeclarationTests
{
    [Test]
    public void The_declarations_of_a_hyperframes_page_are_read_from_its_markup()
    {
        const string html = """
            <!doctype html>
            <html data-composition-id="demo" data-composition-variables='[
              {"id":"title","type":"string","label":"Title","default":"Hello"},
              {"id":"count","type":"number","label":"Count","default":3},
              {"id":"accent","type":"color","default":"#ff8800"},
              {"id":"show","type":"boolean","default":true},
              {"id":"mode","type":"choice","default":"a"}
            ]'>
            <body></body></html>
            """;

        IReadOnlyList<HtmlVariableDeclaration> declarations = HtmlVariableDeclaration.ReadMarkup(html);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                declarations.Select(d => d.Id),
                Is.EqualTo(new[] { "title", "count", "accent", "show", "mode" })
            );
            Assert.That(
                declarations.Select(d => d.Type),
                Is.EqualTo(new[] { "string", "number", "color", "boolean", "choice" })
            );
            Assert.That(declarations[0].Label, Is.EqualTo("Title"));
            Assert.That(declarations[2].Label, Is.Null);
            Assert.That(declarations[0].Default!.Value.GetString(), Is.EqualTo("Hello"));
            Assert.That(declarations[1].Default!.Value.GetSingle(), Is.EqualTo(3f));
            Assert.That(declarations[3].Default!.Value.ValueKind, Is.EqualTo(JsonValueKind.True));
        }
    }

    [Test]
    public void An_attribute_in_double_quotes_is_read_after_its_entities_are_decoded()
    {
        const string html =
            "<html data-composition-variables=\"[{&quot;id&quot;:&quot;a&quot;,&quot;type&quot;:&quot;Number&quot;,&quot;default&quot;:1.5}]\"></html>";

        IReadOnlyList<HtmlVariableDeclaration> declarations = HtmlVariableDeclaration.ReadMarkup(html);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(declarations, Has.Count.EqualTo(1));
            Assert.That(declarations[0].Id, Is.EqualTo("a"));
            Assert.That(declarations[0].Type, Is.EqualTo("number"), "The type is lower case.");
            Assert.That(declarations[0].Default!.Value.GetDouble(), Is.EqualTo(1.5));
        }
    }

    [Test]
    public void A_variable_declared_twice_keeps_its_first_declaration()
    {
        IReadOnlyList<HtmlVariableDeclaration> declarations = HtmlVariableDeclaration.Parse([
            """[{"id":"a","type":"string","default":"first"},{"id":"a","type":"number","default":2}]""",
            """[{"id":"a","type":"boolean"},{"id":"b"}]""",
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(declarations.Select(d => d.Id), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(declarations[0].Type, Is.EqualTo("string"));
            Assert.That(declarations[1].Type, Is.EqualTo("string"), "A declaration without a type is text.");
        }
    }

    [TestCase("not json")]
    [TestCase("{\"id\":\"a\"}")]
    [TestCase("[1, \"a\", null, {\"type\":\"string\"}, {\"id\":\"\"}, {\"id\":5}]")]
    [TestCase("")]
    public void What_is_not_a_declaration_declares_nothing(string attribute)
    {
        Assert.That(HtmlVariableDeclaration.Parse([attribute]), Is.Empty);
    }

    [Test]
    public void A_page_without_the_attribute_or_a_file_that_is_not_there_declares_nothing()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HtmlVariableDeclaration.ReadMarkup("<html></html>"), Is.Empty);
            Assert.That(
                HtmlVariableDeclaration.ReadFile(
                    Path.Combine(Path.GetTempPath(), "beutl-missing-" + Guid.NewGuid().ToString("N") + ".html")
                ),
                Is.Empty
            );
        }
    }
}
