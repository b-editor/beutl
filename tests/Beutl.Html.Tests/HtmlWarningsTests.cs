namespace Beutl.Html.Tests;

/// <summary>What a page reported to two draws of one frame, put together.</summary>
public sealed class HtmlWarningsTests
{
    [Test]
    public void What_the_second_draw_reported_follows_what_the_first_did_without_saying_a_report_twice()
    {
        string[] joined = HtmlWarnings.Join(["console: a", "seek threw: b"], ["seek threw: b", "console: c"]);

        Assert.That(joined, Is.EqualTo(new[] { "console: a", "seek threw: b", "console: c" }));
    }

    [Test]
    public void A_page_that_reported_once_to_the_first_draw_has_it_in_the_frame()
    {
        string[] joined = HtmlWarnings.Join(["seek threw: b"], []);

        Assert.That(joined, Is.EqualTo(new[] { "seek threw: b" }));
    }

    [Test]
    public void A_page_that_reports_only_to_the_second_draw_has_it_in_the_frame()
    {
        string[] joined = HtmlWarnings.Join([], ["console: c"]);

        Assert.That(joined, Is.EqualTo(new[] { "console: c" }));
    }

    [Test]
    public void Two_draws_with_nothing_to_report_have_nothing()
    {
        Assert.That(HtmlWarnings.Join([], []), Is.Empty);
    }

    [Test]
    public void A_joined_list_is_a_list_of_its_own()
    {
        string[] first = ["console: a"];

        string[] joined = HtmlWarnings.Join(first, []);

        Assert.That(joined, Is.Not.SameAs(first));
    }
}
