extern alias CefWorker;

using System.Text.Json;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>How the worker ranks the clips of a page from the browser's DOM snapshot, which needs no browser to check.</summary>
public class PagePaintOrderTests
{
    private static IReadOnlyList<PageClipFact> Read(string snapshot, params string[] ids)
    {
        using JsonDocument document = JsonDocument.Parse(snapshot);
        return PageSessionSupport.ReadPaintOrder(document.RootElement, ids);
    }

    [Test]
    public void Clips_are_ranked_from_the_one_painted_first_and_those_that_paint_nothing_have_0()
    {
        // html > body > three divs, a, b and c. The browser paints b first, then a; c has a box that is not painted.
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "body", "div", "id", "a", "b", "c"],
              "documents": [ {
                "nodes": { "parentIndex": [-1, 0, 1, 1, 1],
                           "attributes": [[], [], [3, 4], [3, 5], [3, 6]] },
                "layout": { "nodeIndex": [0, 1, 2, 3, 4], "paintOrders": [1, 1, 4, 3, 0] } } ] }
            """,
            "a", "b", "c");

        Assert.That(facts.Select(f => (f.Id, f.PaintOrder)), Is.EqualTo(new[] { ("b", 1), ("a", 2), ("c", 0) }));
    }

    [Test]
    public void Clips_in_the_layer_of_the_page_are_ranked_and_a_clip_without_a_box_has_0()
    {
        // The browser gives the layer of the root element the order 1, and the clips that are not positioned are in it. They are painted in
        // the order of the document, and are not taken for clips that paint nothing. The clip "gone" has no box, as one that is not displayed.
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "body", "div", "id", "first", "second", "gone"],
              "documents": [ {
                "nodes": { "parentIndex": [-1, 0, 1, 1, 1],
                           "attributes": [[], [], [3, 4], [3, 5], [3, 6]] },
                "layout": { "nodeIndex": [0, 1, 2, 3], "paintOrders": [1, 1, 1, 1] } } ] }
            """,
            "first", "second", "gone");

        Assert.That(facts.Select(f => (f.Id, f.PaintOrder)), Is.EqualTo(new[] { ("first", 1), ("second", 2), ("gone", 0) }));
    }

    [Test]
    public void Boxes_that_share_a_paint_order_are_painted_in_the_order_of_the_document()
    {
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "div", "id", "first", "second", "third"],
              "documents": [ {
                "nodes": { "parentIndex": [-1, 0, 0, 0], "attributes": [[], [2, 5], [2, 3], [2, 4]] },
                "layout": { "nodeIndex": [0, 1, 2, 3], "paintOrders": [1, 2, 2, 2] } } ] }
            """,
            "first", "second", "third");

        // "third" is the first div of the document here, then "first", then "second".
        Assert.That(facts.Select(f => f.Id), Is.EqualTo(new[] { "third", "first", "second" }));
    }

    [Test]
    public void A_clip_is_where_the_first_box_in_it_is_painted_and_not_only_its_own_box()
    {
        // The div a has no box of its own; the span in it is painted at 5, and b is painted at 3.
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "div", "span", "id", "a", "b"],
              "documents": [ {
                "nodes": { "parentIndex": [-1, 0, 1, 0], "attributes": [[], [3, 4], [], [3, 5]] },
                "layout": { "nodeIndex": [0, 2, 3], "paintOrders": [1, 5, 3] } } ] }
            """,
            "a", "b");

        Assert.That(facts.Select(f => (f.Id, f.PaintOrder)), Is.EqualTo(new[] { ("b", 1), ("a", 2) }));
    }

    [Test]
    public void An_empty_id_is_skipped_and_the_other_clips_are_ranked()
    {
        // The browser writes the index -1 for an empty string, such as the value of id="".
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "div", "id", "a"],
              "documents": [ { "nodes": { "parentIndex": [-1, 0, 0], "attributes": [[], [2, -1], [2, 3]] },
                               "layout": { "nodeIndex": [0, 1, 2], "paintOrders": [1, 2, 3] } } ] }
            """,
            "a");

        Assert.That(facts.Select(f => (f.Id, f.PaintOrder)), Is.EqualTo(new[] { ("a", 1) }));
    }

    [Test]
    public void A_clip_that_the_page_does_not_have_is_left_out()
    {
        IReadOnlyList<PageClipFact> facts = Read(
            """
            { "strings": ["html", "div", "id", "a"],
              "documents": [ { "nodes": { "parentIndex": [-1, 0], "attributes": [[], [2, 3]] },
                               "layout": { "nodeIndex": [0, 1], "paintOrders": [1, 2] } } ] }
            """,
            "a", "missing");

        Assert.That(facts.Select(f => f.Id), Is.EqualTo(new[] { "a" }));
    }
}
