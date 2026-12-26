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

        Task[] writing =
        [
            .. Enumerable
                .Range(0, Writers)
                .Select(w =>
                    Task.Run(() =>
                    {
                        for (int i = 0; i < PerWriter; i++)
                        {
                            warnings.Add($"writer {w} entry {i}");
                        }
                    })
                ),
        ];
        Task.WaitAll(writing);
        stop.Cancel();
        reader.Wait();

        string[] all = warnings.ToArray();
        Assert.That(all, Has.Length.EqualTo(PageWarnings.MaxCount + 1));
        Assert.That(all[^1], Is.EqualTo($"{Writers * PerWriter - PageWarnings.MaxCount} more warnings were left out."));
    }

    [Test]
    public void TakeAll_returns_snapshot_with_omission_note_and_clears_buffer()
    {
        var warnings = new PageWarnings();
        for (int i = 0; i < PageWarnings.MaxCount + 2; i++)
        {
            warnings.Add($"entry {i}");
        }

        string[] drained = warnings.TakeAll();

        Assert.Multiple(() =>
        {
            Assert.That(drained, Has.Length.EqualTo(PageWarnings.MaxCount + 1));
            Assert.That(drained[^1], Is.EqualTo("2 more warnings were left out."));
            Assert.That(warnings.ToArray(), Is.Empty);
        });
    }

    [Test]
    public void Load_warnings_are_delivered_once_before_frame_warnings_and_deduplicated()
    {
        var warnings = new PageWarnings();
        warnings.Add("stale");
        warnings.BeginLoad();
        warnings.Add("console: load failed");
        warnings.Add("console: load failed");
        warnings.Add("contract missing");

        string[] load = warnings.CompleteLoad(["contract missing", "contract detail"]);
        Assert.That(load, Is.EqualTo(new[] { "console: load failed", "contract missing", "contract detail" }));

        warnings.Add("console: post-load");
        warnings.BeginRender();
        warnings.Add("console: load failed");
        warnings.Add("console: frame");
        warnings.ClearAfterLoad();

        string[] firstFrame = warnings.TakeFrameWarnings();
        Assert.That(
            firstFrame,
            Is.EqualTo(
                new[]
                {
                    "console: load failed",
                    "contract missing",
                    "contract detail",
                    "console: post-load",
                    "console: frame",
                }
            )
        );

        warnings.BeginRender();
        Assert.That(warnings.TakeFrameWarnings(), Is.Empty);
    }

    [Test]
    public void Auxiliary_query_preserves_pending_load_warnings_for_next_render()
    {
        var warnings = new PageWarnings();
        warnings.BeginLoad();
        warnings.Add("console: load boom");
        warnings.CompleteLoad([]);

        warnings.BeginAuxiliaryQuery();
        warnings.Add("console: query noise");
        warnings.ClearAfterLoad();

        warnings.BeginRender();
        Assert.That(warnings.TakeFrameWarnings(), Is.EqualTo(new[] { "console: load boom" }));
    }

    [Test]
    public void MergeWarnings_handles_empty_inputs_and_deduplicates_both_lists()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PageWarnings.MergeWarnings([], []), Is.Empty);
            Assert.That(
                PageWarnings.MergeWarnings(["a", "a", "b"], ["b", "c", "c"]),
                Is.EqualTo(new[] { "a", "b", "c" })
            );
        });
    }

    [Test]
    public void AddConsoleError_formats_short_and_long_uncaught_errors_preserving_source_location()
    {
        var warnings = new PageWarnings();
        warnings.AddConsoleError("boom", "script.js", 12);
        warnings.AddConsoleError("Uncaught Error: fail", "script.js", 12);
        warnings.AddConsoleError("Uncaught Error at script.js:9", "script.js", 9);
        warnings.AddConsoleError("Uncaught Error: no source", null, 5);
        warnings.AddConsoleError("Uncaught Error: bad line", "script.js", 0);

        string longMessage = "Uncaught Error: " + new string('x', PageWarnings.MaxLength + 100);
        warnings.AddConsoleError(longMessage, "script.js", 42);

        const string Prefix = "console: ";
        const string Shortened = "... (shortened)";
        const string Suffix = " (script.js:42)";
        int budget = PageWarnings.MaxLength - Prefix.Length - Shortened.Length - Suffix.Length;
        string surrogateBoundary = new string('a', budget - 1) + "\U0001F600" + new string('b', 100);
        warnings.AddConsoleError(surrogateBoundary, "script.js", 42);
        string uncaughtSurrogate = "Uncaught " + new string('a', budget - 10) + "\U0001F600" + new string('b', 100);
        warnings.AddConsoleError(uncaughtSurrogate, "script.js", 42);

        string longSource = new string('s', PageWarnings.MaxLength);
        warnings.AddConsoleError("Uncaught Error: tiny budget", longSource, 7);

        string longMessageAndSource = "Uncaught Error: " + new string('y', PageWarnings.MaxLength);
        int maxSuffixLength = PageWarnings.MaxLength - Prefix.Length - Shortened.Length - 32;
        int sourceBudget = maxSuffixLength - " (".Length - "...".Length - ":7)".Length;
        string surrogateSource =
            new string('s', sourceBudget - 1) + "\U0001F600" + new string('t', PageWarnings.MaxLength);
        warnings.AddConsoleError(longMessageAndSource, surrogateSource, 7);

        warnings.AddConsoleError("Uncaught Error: script.js", "script.js", 12);
        warnings.AddConsoleError(
            "Uncaught Error: " + new string('z', PageWarnings.MaxLength) + " script.js:9",
            "script.js",
            9
        );

        string[] entries = warnings.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(entries[0], Is.EqualTo("console: boom"));
            Assert.That(entries[1], Is.EqualTo("console: Uncaught Error: fail (script.js:12)"));
            Assert.That(entries[2], Is.EqualTo("console: Uncaught Error at script.js:9"));
            Assert.That(entries[3], Is.EqualTo("console: Uncaught Error: no source"));
            Assert.That(entries[4], Is.EqualTo("console: Uncaught Error: bad line"));
            Assert.That(entries[5].Length, Is.LessThanOrEqualTo(PageWarnings.MaxLength));
            Assert.That(entries[5], Does.EndWith("... (shortened) (script.js:42)"));
            Assert.That(entries[6], Does.StartWith("console: "));
            Assert.That(entries[7].Length, Is.LessThanOrEqualTo(PageWarnings.MaxLength));
            Assert.That(entries[7], Does.EndWith("... (shortened) (script.js:42)"));
            Assert.That(entries[7].Any(char.IsHighSurrogate), Is.False);
            Assert.That(entries[8].Length, Is.LessThanOrEqualTo(PageWarnings.MaxLength));
            Assert.That(entries[8], Does.EndWith("...:7)"));
            Assert.That(entries[9].Length, Is.LessThanOrEqualTo(PageWarnings.MaxLength));
            Assert.That(entries[9], Does.EndWith("...:7)").And.Contain("... (shortened) ("));
            Assert.That(entries[9].Any(char.IsHighSurrogate), Is.False);
            Assert.That(entries[10], Is.EqualTo("console: Uncaught Error: script.js (script.js:12)"));
            Assert.That(entries[11].Length, Is.LessThanOrEqualTo(PageWarnings.MaxLength));
            Assert.That(entries[11], Does.EndWith("... (shortened) (script.js:9)"));
        });
    }

    [Test]
    public void TakeFrameWarnings_combines_omitted_counts_when_load_and_frame_both_overflow()
    {
        var warnings = new PageWarnings();
        warnings.BeginLoad();
        for (int i = 0; i < PageWarnings.MaxCount + 3; i++)
        {
            warnings.Add("load " + i);
        }

        string[] load = warnings.CompleteLoad([]);
        Assert.That(load[^1], Is.EqualTo("3 more warnings were left out."));

        warnings.BeginRender();
        for (int i = 0; i < PageWarnings.MaxCount + 3; i++)
        {
            warnings.Add("frame " + i);
        }

        string[] firstFrame = warnings.TakeFrameWarnings();
        Assert.Multiple(() =>
        {
            Assert.That(firstFrame, Does.Contain("load 0"));
            Assert.That(firstFrame, Does.Contain("frame 0"));
            Assert.That(
                firstFrame.Count(w => w.EndsWith("more warnings were left out.", StringComparison.Ordinal)),
                Is.EqualTo(1)
            );
            Assert.That(firstFrame[^1], Is.EqualTo("6 more warnings were left out."));
        });
    }
}
