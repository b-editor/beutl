extern alias CefWorker;

using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

public class PageWarningsTests
{
    [Test]
    public void Entries_are_kept_up_to_the_limit_and_the_rest_is_counted_in_a_last_entry()
    {
        var warnings = new PageWarnings();
        for (int i = 0; i < PageWarnings.MaxCount + 7; i++)
        {
            warnings.Add("entry " + i);
        }

        string[] all = warnings.ToArray();

        Assert.That(all, Has.Length.EqualTo(PageWarnings.MaxCount + 1));
        Assert.That(all[0], Is.EqualTo("entry 0"));
        Assert.That(all[PageWarnings.MaxCount - 1], Is.EqualTo("entry " + (PageWarnings.MaxCount - 1)));
        Assert.That(all[^1], Does.StartWith("7 more warnings"));
    }

    [Test]
    public void A_list_within_the_limit_has_no_note()
    {
        var warnings = new PageWarnings();
        warnings.Add("one");
        warnings.Add("two");

        Assert.That(warnings.ToArray(), Is.EqualTo(new[] { "one", "two" }));
    }

    [Test]
    public void A_long_entry_is_shortened_and_says_so()
    {
        var warnings = new PageWarnings();
        warnings.Add(new string('x', 100_000));

        string entry = warnings.ToArray().Single();

        Assert.That(entry.Length, Is.LessThan(PageWarnings.MaxLength + 40));
        Assert.That(entry, Does.StartWith(new string('x', PageWarnings.MaxLength)).And.EndWith("(shortened)"));
    }

    [Test]
    public void An_entry_is_not_cut_inside_a_surrogate_pair()
    {
        var warnings = new PageWarnings();
        // A pair that starts on the last character that is kept.
        warnings.Add(new string('x', PageWarnings.MaxLength - 1) + "\U0001F600" + "tail");

        string entry = warnings.ToArray().Single();

        Assert.That(entry, Does.StartWith(new string('x', PageWarnings.MaxLength - 1)).And.EndWith("(shortened)"));
        Assert.That(entry.Any(char.IsHighSurrogate), Is.False);
    }

    [Test]
    public void Clearing_starts_a_new_frame_with_nothing_left_out()
    {
        var warnings = new PageWarnings();
        for (int i = 0; i < PageWarnings.MaxCount + 3; i++)
        {
            warnings.Add("entry");
        }

        warnings.Clear();
        warnings.Add("after");

        Assert.That(warnings.ToArray(), Is.EqualTo(new[] { "after" }));
    }

    [Test]
    public void Entries_from_several_threads_are_all_accounted_for_while_a_frame_reads_them()
    {
        // Blocked requests are reported from the IO thread of CEF while the main thread takes the list for the frame's answer.
        var warnings = new PageWarnings();
        const int Writers = 4;
        const int PerWriter = 5000;
        using var stop = new CancellationTokenSource();
        Task reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                string[] snapshot = warnings.ToArray();
                Assert.That(snapshot.Length, Is.LessThanOrEqualTo(PageWarnings.MaxCount + 1));
            }
        });

        Task[] writing = [.. Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < PerWriter; i++)
            {
                warnings.Add($"writer {w} entry {i}");
            }
        }))];
        Task.WaitAll(writing);
        stop.Cancel();
        reader.Wait();

        string[] all = warnings.ToArray();
        Assert.That(all, Has.Length.EqualTo(PageWarnings.MaxCount + 1));
        Assert.That(all[^1], Is.EqualTo($"{Writers * PerWriter - PageWarnings.MaxCount} more warnings were left out."));
    }
}
