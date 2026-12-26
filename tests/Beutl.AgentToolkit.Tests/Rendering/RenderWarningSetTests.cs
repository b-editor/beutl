using Beutl.AgentToolkit.Rendering;

namespace Beutl.AgentToolkit.Tests.Rendering;

/// <summary>The warnings of a render that draws many frames: each is said once, and a page that never stops talking is kept short.</summary>
public sealed class RenderWarningSetTests
{
    [Test]
    public void A_warning_that_comes_again_is_kept_once_and_in_the_order_it_first_came()
    {
        var set = new RenderWarningSet();

        set.AddRange(["b", "a"]);
        set.AddRange(["a", "c", "b"]);

        Assert.That(set.ToList(), Is.EqualTo(new[] { "b", "a", "c" }));
    }

    [Test]
    public void Warnings_beyond_the_most_that_are_kept_are_counted_and_said_in_a_last_one()
    {
        var set = new RenderWarningSet();
        string[] all = [.. Enumerable.Range(0, RenderWarningSet.MaxCount + 7).Select(i => $"warning {i}")];

        set.AddRange(all);
        set.AddRange(all.Take(RenderWarningSet.MaxCount));

        IReadOnlyList<string> kept = set.ToList();
        Assert.Multiple(() =>
        {
            Assert.That(kept, Has.Count.EqualTo(RenderWarningSet.MaxCount + 1));
            Assert.That(
                kept.Take(RenderWarningSet.MaxCount),
                Is.EqualTo(all.Take(RenderWarningSet.MaxCount)),
                "the first ones are the ones kept"
            );
            Assert.That(kept[^1], Is.EqualTo("7 more warnings were left out."));
        });
    }

    [Test]
    public void A_render_with_few_warnings_has_no_note()
    {
        var set = new RenderWarningSet();

        set.AddRange(Enumerable.Range(0, RenderWarningSet.MaxCount).Select(i => $"warning {i}"));

        Assert.That(set.ToList(), Has.Count.EqualTo(RenderWarningSet.MaxCount).And.None.Contain("left out"));
    }
}
