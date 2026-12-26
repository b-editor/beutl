extern alias CefWorker;

using System.Text.Json;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>The script that gives a page its variables.</summary>
public class PageBootstrapTests
{
    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Nothing_means_no_variables(string? variables) =>
        Assert.That(PageSessionSupport.BuildBootstrap(variables), Does.Contain("JSON.parse(\"{}\")"));

    [TestCase("[1,2]")]
    [TestCase("1")]
    [TestCase("\"text\"")]
    [TestCase("null")]
    [TestCase("{")]
    [TestCase("{\"a\":}")]
    [TestCase("not json")]
    public void Values_that_are_not_a_json_object_are_refused(string variables) =>
        Assert.Throws<ArgumentException>(() => PageSessionSupport.BuildBootstrap(variables));

    [Test]
    public void The_values_go_in_as_the_text_of_one_string_that_the_page_parses()
    {
        const string Variables = "{ \"text\": \"\\\"});window.__pwned=1;({a:\\\"\", \"n\": 1 }";

        string script = PageSessionSupport.BuildBootstrap(Variables);

        // The object, as written, is the content of a JSON string literal, so that nothing in it is part of the script.
        string literal = JsonSerializer.Serialize(JsonDocument.Parse(Variables).RootElement.GetRawText());
        Assert.That(script, Does.Contain("JSON.parse(" + literal + ")"));
        Assert.That(script, Does.Not.Contain("__VARIABLES__"));
        Assert.That(
            script.Split("JSON.parse(", StringSplitOptions.None),
            Has.Length.EqualTo(3),
            "the template parses the declarations of a page too, and nothing else is parsed"
        );
    }
}
