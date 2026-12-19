using Beutl.Media.Html;

namespace Beutl.UnitTests.Engine.Html;

[TestFixture]
public sealed class HtmlClipSetTests
{
    [Test]
    public void Two_sets_that_name_the_same_parts_are_equal_whatever_order_they_were_made_in()
    {
        HtmlClipSet first = HtmlClipSet.Create(true, ["b", "a", "c"]);
        HtmlClipSet second = HtmlClipSet.Create(true, ["c", "a", "b", "a"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(second));
            Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
            Assert.That(first == second, Is.True);
            Assert.That(first.ClipIds, Is.EqualTo(new[] { "a", "b", "c" }), "in ordinal order, each once");
            Assert.That(first.ToString(), Is.EqualTo("page+a+b+c"));
        }
    }

    [Test]
    public void The_page_is_part_of_what_makes_a_set()
    {
        HtmlClipSet withPage = HtmlClipSet.Create(true, ["a", "b"]);
        HtmlClipSet without = HtmlClipSet.Create(false, ["a", "b"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withPage, Is.Not.EqualTo(without));
            Assert.That(withPage != without, Is.True);
            Assert.That(without.ToString(), Is.EqualTo("a+b"));
            Assert.That(HtmlClipSet.Create(true, []), Is.SameAs(HtmlClipSet.PageOnly));
            Assert.That(HtmlClipSet.PageOnly.ToString(), Is.EqualTo("page"));
        }
    }

    [Test]
    public void A_clip_with_no_id_is_not_a_clip()
    {
        HtmlClipSet set = HtmlClipSet.Create(false, ["a", "", "b"]);

        Assert.That(set.ClipIds, Is.EqualTo(new[] { "a", "b" }));
        Assert.Throws<ArgumentException>(() => HtmlClipSet.ForClip(""));
        Assert.Throws<ArgumentNullException>(() => HtmlClipSet.Create(false, null!));
    }

    [Test]
    public void The_clip_id_of_an_element_of_a_composition_is_a_set_of_one_part_and_none_is_the_whole_page()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HtmlClipSet.FromClipId(null), Is.Null);
            Assert.That(HtmlClipSet.FromClipId(""), Is.SameAs(HtmlClipSet.PageOnly));
            Assert.That(HtmlClipSet.FromClipId("intro"), Is.EqualTo(HtmlClipSet.ForClip("intro")));

            Assert.That(HtmlClipSet.PageOnly.TryGetSingle(out string? page), Is.True);
            Assert.That(page, Is.Empty);
            Assert.That(HtmlClipSet.ForClip("intro").TryGetSingle(out string? clip), Is.True);
            Assert.That(clip, Is.EqualTo("intro"));
            Assert.That(HtmlClipSet.Create(true, ["a"]).TryGetSingle(out _), Is.False);
            Assert.That(HtmlClipSet.Create(false, ["a", "b"]).TryGetSingle(out _), Is.False);
            Assert.That(HtmlClipSet.Create(false, []).TryGetSingle(out _), Is.False);
        }
    }

    [Test]
    public void A_set_says_whether_it_names_a_clip()
    {
        HtmlClipSet set = HtmlClipSet.Create(false, ["alpha", "beta", "gamma"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(set.Contains("beta"), Is.True);
            Assert.That(set.Contains("delta"), Is.False);
            Assert.That(set.Contains("Beta"), Is.False, "ids are compared as they are written");
        }
    }
}
