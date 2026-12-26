using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// The clip as the scene draws it, with a browser that is a fake: where its pixels land, what stays transparent, and what
/// the clip does when the page fails.
/// </summary>
[TestFixture]
public sealed class HtmlClipRenderTests
{
    private const int FrameWidth = 64;
    private const int FrameHeight = 48;
    private const double ElementStart = 2;

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<html></html>");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void The_page_is_drawn_at_the_time_of_the_element()
    {
        var provider = new FakeHtmlPageProvider { Duration = 5 };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap atStart = RenderFrame(renderer, 0);
            using Bitmap later = RenderFrame(renderer, 0.5);
            using Bitmap last = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(atStart, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0), 40, 0));
                AssertNear(Pixel(later, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                AssertNear(Pixel(last, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(1), 40, 0));
                Assert.That(provider.Renders.Select(r => r.Seconds), Is.EqualTo(new[] { 0.0, 0.5, 1.0 }).Within(1e-9));
            }
        });
    }

    [Test]
    public void A_page_that_is_as_it_was_is_drawn_once_and_shows_the_same_picture_for_the_frames_that_follow()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 5,
            SupportsReuse = true,
            AsItWas = static (_, _) => true,
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap first = RenderFrame(renderer, 0.5);
            using Bitmap second = RenderFrame(renderer, 0.5 + (1 / 30.0));
            using Bitmap third = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.RenderCount, Is.EqualTo(1));
                // The page was at 0.5 when it drew the frame, and it is that frame that is shown.
                AssertNear(Pixel(first, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                AssertNear(Pixel(second, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                AssertNear(Pixel(third, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
            }
        });
    }

    [Test]
    public void A_page_that_moves_is_drawn_for_every_frame_whatever_it_is_asked()
    {
        // The page says it is as it was only where it is the same time; every frame is another time.
        var provider = new FakeHtmlPageProvider
        {
            Duration = 5,
            SupportsReuse = true,
            AsItWas = static (drawn, now) => drawn == now,
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap first = RenderFrame(renderer, 0.5);
            using Bitmap second = RenderFrame(renderer, 0.5 + (1 / 30.0));
            using Bitmap third = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.RenderCount, Is.EqualTo(3));
                AssertNear(Pixel(first, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                AssertNear(Pixel(second, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5 + (1 / 30.0)), 40, 0));
                AssertNear(Pixel(third, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(1), 40, 0));
            }
        });
    }

    [Test]
    public void What_the_page_leaves_empty_stays_transparent()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                // The picture is resampled with a filter that carries a little of an edge to the pixel beside it.
                Assert.That(Pixel(frame, 29, 0).A, Is.EqualTo(255));
                Assert.That(Pixel(frame, 34, 0).A, Is.Zero);
                Assert.That(Pixel(frame, 63, 47).A, Is.Zero);
                Assert.That(Pixel(frame, 56, 24), Is.EqualTo(Color.FromArgb(0, 0, 0, 0)));
            }
        });
    }

    [Test]
    public void The_page_is_laid_out_at_the_scene_size_unless_the_clip_has_a_size_of_its_own()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0).Dispose();
            clip.Width.Value = 32;
            clip.Height.Value = 16;
            RenderFrame(renderer, 0).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.Opened, Has.Count.EqualTo(2));
                Assert.That(
                    (provider.Opened[0].Width, provider.Opened[0].Height),
                    Is.EqualTo((FrameWidth, FrameHeight))
                );
                Assert.That((provider.Opened[1].Width, provider.Opened[1].Height), Is.EqualTo((32, 16)));
                Assert.That(provider.Opened[0].EntryFile, Is.EqualTo("index.html"));
                Assert.That(provider.Opened[0].Folder, Is.EqualTo(_folder));
            }
        });
    }

    [Test]
    public void A_larger_output_asks_the_page_for_more_pixels_per_pixel_of_the_page()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();

        WithRenderer(
            clip,
            provider,
            renderer =>
            {
                using Bitmap frame = RenderFrame(renderer, 0.5);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(provider.Opened[0].DeviceScaleFactor, Is.EqualTo(2f));
                    Assert.That(
                        (provider.Opened[0].Width, provider.Opened[0].Height),
                        Is.EqualTo((FrameWidth, FrameHeight))
                    );
                    Assert.That(frame.Width, Is.EqualTo(FrameWidth * 2));
                    AssertNear(Pixel(frame, 16, 48), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                    Assert.That(Pixel(frame, 100, 48).A, Is.Zero);
                }
            },
            renderScale: 2f
        );
    }

    [Test]
    public void A_page_that_fails_leaves_the_frame_empty_and_the_next_frame_is_drawn_again()
    {
        int attempts = 0;
        var provider = new FakeHtmlPageProvider
        {
            RenderFailure = (_, _) => ++attempts == 2 ? new HtmlPageException("The renderer stopped.") : null,
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap good = RenderFrame(renderer, 0.5);
            string? beforeFailure = clip.RenderError;
            using Bitmap failed = RenderFrame(renderer, 1);
            string? afterFailure = clip.RenderError;
            using Bitmap recovered = RenderFrame(renderer, 1.5);

            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(good, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(0.5), 40, 0));
                Assert.That(beforeFailure, Is.Null);
                Assert.That(Pixel(failed, 8, 24).A, Is.Zero, "A frame that could not be drawn is empty.");
                Assert.That(afterFailure, Is.EqualTo("The renderer stopped."));
                AssertNear(Pixel(recovered, 8, 24), Color.FromRgb(FakeHtmlPageProvider.RedAt(1.5), 40, 0));
                Assert.That(clip.RenderError, Is.Null, "A clip that draws again no longer reports the failure.");
                Assert.That(provider.Opened, Has.Count.EqualTo(2), "The page was opened again after the failure.");
            }
        });
    }

    [Test]
    public void Without_a_browser_the_clip_draws_nothing_and_says_why()
    {
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider: null, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 8, 24).A, Is.Zero);
                Assert.That(clip.RenderError, Does.Contain("no browser"));
            }
        });
    }

    // The error log is read for failures, and every new install finds the browser being downloaded when its first HTML clip is drawn:
    // that is told as information, once, and only a browser that cannot be had, or a page that failed, is an error.
    [TestCase(
        HtmlPageFailure.RendererInstalling,
        LogLevel.Information,
        TestName = "A_browser_that_is_being_downloaded_is_logged_once_as_information_and_not_as_an_error"
    )]
    [TestCase(
        HtmlPageFailure.RendererMissing,
        LogLevel.Error,
        TestName = "A_browser_that_cannot_be_had_is_logged_once_as_an_error"
    )]
    [TestCase(HtmlPageFailure.Failed, LogLevel.Error, TestName = "A_page_that_failed_is_logged_once_as_an_error")]
    [TestCase(
        HtmlPageFailure.PageMissing,
        LogLevel.Error,
        TestName = "A_page_that_is_missing_is_logged_once_as_an_error"
    )]
    public void A_page_that_is_not_drawn_is_logged_once_at_the_level_of_its_kind(
        HtmlPageFailure kind,
        LogLevel expected
    )
    {
        // Every test of the process logs to the same category, so the line is found by its reason.
        string reason = $"Not drawn, {kind}, {Guid.NewGuid():N}.";
        using var logs = new CapturingLoggerProvider(category => category == typeof(HtmlClip).FullName);
        Log.LoggerFactory.AddProvider(logs);
        var provider = new FakeHtmlPageProvider { OpenFailure = _ => new HtmlPageException(reason, kind) };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            // The clip asks again on every frame, and says the reason once.
            RenderFrame(renderer, 0.5).Dispose();
            RenderFrame(renderer, 1).Dispose();
            RenderFrame(renderer, 1.5).Dispose();
        });

        (LogLevel Level, string Message)[] told =
        [
            .. logs.Records.Where(record => record.Message.Contains(reason, StringComparison.Ordinal)),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(told, Has.Length.EqualTo(1), "The reason is logged once, however many frames ask.");
            Assert.That(told.Select(record => record.Level), Is.EqualTo(new[] { expected }));
            Assert.That(
                clip.RenderError,
                Is.EqualTo(reason),
                "Whatever the level, the clip says why it draws nothing."
            );
        }
    }

    [Test]
    public void A_page_that_is_not_there_draws_nothing_and_says_why()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip clip = CreateClip();
        File.Delete(Path.Combine(_folder, "index.html"));

        WithRenderer(clip, provider, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer, 0.5);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 8, 24).A, Is.Zero);
                Assert.That(clip.RenderError, Does.Contain("not there"));
                Assert.That(provider.Opened, Is.Empty);
            }
        });
    }

    [Test]
    public void Clips_of_one_page_at_one_size_share_the_open_page()
    {
        var provider = new FakeHtmlPageProvider();
        HtmlClip first = CreateClip();
        HtmlClip second = CreateClip();

        WithRenderer(
            first,
            provider,
            renderer =>
            {
                RenderFrame(renderer, 0.5).Dispose();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(provider.Opened, Has.Count.EqualTo(1));
                    Assert.That(
                        provider.RenderCount,
                        Is.EqualTo(1),
                        "The second clip is at the same frame, which is kept."
                    );
                }
            },
            extra: second
        );
    }

    [Test]
    public void A_variable_that_changes_is_handed_to_the_page_with_its_frame()
    {
        var provider = new FakeHtmlPageProvider { Duration = 5 };
        HtmlClip clip = CreateClip();
        var size = new HtmlNumberVariable { Name = { Value = "size" }, Value = { Value = 1f } };
        clip.Variables.Add(size);

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            size.Value.Value = 2f;
            RenderFrame(renderer, 0.5).Dispose();

            Assert.That(
                provider.Renders.Select(r => r.Variables),
                Is.EqualTo(new[] { "{\"size\":1}", "{\"size\":2}" })
            );
        });
    }

    // A page can take its length from a variable (#5805). The original length of a clip is the length that its page gave for the values that
    // the clip was last drawn with: the page says it again each time that new values load it.
    [Test]
    public void The_original_length_of_a_clip_is_the_length_of_its_page_for_the_values_it_was_last_drawn_with()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = static variables => variables == "{\"seconds\":3}" ? 3 : 8,
        };
        HtmlClip clip = CreateClip();
        var seconds = new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 3f } };
        clip.Variables.Add(seconds);
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            double drawn = OriginalSeconds(clip, decoders);
            seconds.Value.Value = 8f;
            // It has not been drawn with the new value yet: its page was 3 seconds for the value that it was drawn with.
            double beforeDrawing = OriginalSeconds(clip, decoders);
            RenderFrame(renderer, 0.5).Dispose();
            double changed = OriginalSeconds(clip, decoders);
            seconds.Value.Value = 3f;
            RenderFrame(renderer, 0.5).Dispose();
            double back = OriginalSeconds(clip, decoders);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(drawn, Is.EqualTo(3).Within(1e-6));
                Assert.That(beforeDrawing, Is.EqualTo(3).Within(1e-6));
                Assert.That(changed, Is.EqualTo(8).Within(1e-6));
                Assert.That(back, Is.EqualTo(3).Within(1e-6));
            }
        });
    }

    [Test]
    public void Two_clips_of_one_page_with_other_values_are_each_as_long_as_the_page_says_for_theirs()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = static variables => variables == "{\"seconds\":3}" ? 3 : 8,
        };
        HtmlClip first = CreateClip();
        first.Variables.Add(new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 3f } });
        HtmlClip second = CreateClip();
        second.Variables.Add(new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 8f } });
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(
            first,
            provider,
            renderer =>
            {
                // The second is drawn after the first, so the last length that any page of the file gave is its.
                RenderFrame(renderer, 0.5).Dispose();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(OriginalSeconds(first, decoders), Is.EqualTo(3).Within(1e-6));
                    Assert.That(OriginalSeconds(second, decoders), Is.EqualTo(8).Within(1e-6));
                }
            },
            extra: second
        );
    }

    // The values that the length is asked for are those of the frame that the clip got, and not those that it was evaluated with: a draw that
    // fails (or an evaluation that draws nothing, as a thumbnail's) leaves the clip as long as its page was for what it drew before.
    [Test]
    public void A_clip_whose_draw_with_new_values_fails_keeps_the_length_of_the_values_it_was_last_drawn_with()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = static variables => variables == "{\"seconds\":3}" ? 3 : 8,
            RenderFailure = static (_, variables) =>
                variables == "{\"seconds\":8}" ? new HtmlPageException("The page failed.") : null,
        };
        HtmlClip clip = CreateClip();
        var seconds = new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 3f } };
        clip.Variables.Add(seconds);
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            double drawn = OriginalSeconds(clip, decoders);
            seconds.Value.Value = 8f;
            RenderFrame(renderer, 0.5).Dispose();
            string? error = clip.RenderError;
            double afterFailure = OriginalSeconds(clip, decoders);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(drawn, Is.EqualTo(3).Within(1e-6));
                Assert.That(error, Is.EqualTo("The page failed."), "the draw with the new value failed");
                Assert.That(afterFailure, Is.EqualTo(3).Within(1e-6), "the page never said a length for the new value");
            }
        });
    }

    // A page says its length in a number, and a page that means milliseconds (Date.now() is 1.7e12 of them) or just writes 1e20 says one that no media
    // time holds: the conversion throws, and the menu that asks for the original length of an element does not catch it.
    [TestCase(1e20)]
    [TestCase(1.7e12)]
    [TestCase(double.MaxValue)]
    public void A_length_that_a_media_time_cannot_hold_is_not_the_original_length_of_a_clip(double length)
    {
        var provider = new FakeHtmlPageProvider { Duration = length };
        HtmlClip clip = CreateClip();
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();

            bool known = true;
            Assert.DoesNotThrow(() => known = clip.TryGetOriginalDuration(out _, decoders));
            Assert.That(known, Is.False);
        });
    }

    [Test]
    public void The_longest_length_that_a_media_time_holds_is_still_the_original_length_of_a_clip()
    {
        var provider = new FakeHtmlPageProvider { Duration = Math.BitDecrement(MediaTime.MaxValue.ToSeconds()) };
        HtmlClip clip = CreateClip();
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();

            bool known = false;
            MediaTime length = default;
            Assert.DoesNotThrow(() => known = clip.TryGetOriginalDuration(out length, decoders));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(known, Is.True);
                Assert.That(
                    length.Flicks,
                    Is.GreaterThan(long.MaxValue - 4096),
                    "the end of the range, and not a number that was cut short"
                );
            }
        });
    }

    // A clip whose values animate has a set of values for each frame, and the lengths that are kept are let go of at a limit, those of the clips
    // that do not move included. The frame of such a clip is served from the cache when it is asked for again, and the length comes back with it.
    [Test]
    public void The_original_length_of_a_clip_that_does_not_move_survives_the_limit_of_the_lengths_that_are_kept()
    {
        var provider = new FakeHtmlPageProvider
        {
            DurationOf = static variables => variables == "{\"seconds\":3}" ? 3 : 8,
        };
        HtmlFrameService.For(provider).MaxDurations = 2;
        HtmlClip paused = CreateClip();
        paused.Variables.Add(new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 3f } });
        HtmlClip moving = CreateClip();
        var animated = new HtmlNumberVariable { Name = { Value = "seconds" }, Value = { Value = 4f } };
        moving.Variables.Add(animated);
        var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };

        WithRenderer(
            paused,
            provider,
            renderer =>
            {
                RenderFrame(renderer, 0.5).Dispose();
                // The second set of the animated clip fills the limit, and the next lets every length go.
                animated.Value.Value = 5f;
                RenderFrame(renderer, 1).Dispose();
                animated.Value.Value = 6f;
                RenderFrame(renderer, 1).Dispose();
                // The paused clip is at a time that it was drawn at, so its frame comes from the cache.
                RenderFrame(renderer, 0.5).Dispose();

                Assert.That(OriginalSeconds(paused, decoders), Is.EqualTo(3).Within(1e-6));
            },
            extra: moving
        );
    }

    [Test]
    public void A_clip_of_a_composition_is_at_the_time_of_the_scene_and_asks_the_page_for_itself()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlClip clip = CreateClip();
        clip.ClipId.Value = "intro";

        WithRenderer(clip, provider, renderer =>
        {
            // The element starts at 2 seconds: 3 seconds of the scene are 3 seconds into the composition, and 1 into the element.
            RenderFrame(renderer, 1).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.RenderedClips, Has.Count.EqualTo(1));
                Assert.That(provider.RenderedClips[0].Seconds, Is.EqualTo(3).Within(1e-9));
                Assert.That(provider.RenderedClips[0].ClipId, Is.EqualTo("intro"));
            }
        });
    }

    [Test]
    public void The_page_without_its_clips_asks_for_an_empty_clip_id_and_a_page_that_is_whole_for_none()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlClip background = CreateClip();
        background.ClipId.Value = string.Empty;
        HtmlClip whole = CreateClip();

        WithRenderer(
            background,
            provider,
            renderer =>
            {
                RenderFrame(renderer, 1).Dispose();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        provider.RenderedClips.Select(r => r.ClipId),
                        Is.EquivalentTo(new string?[] { string.Empty, null })
                    );
                    Assert.That(
                        provider.RenderedClips.Single(r => r.ClipId is null).Seconds,
                        Is.EqualTo(1).Within(1e-9),
                        "a whole page is at the time of its element"
                    );
                    Assert.That(
                        provider.RenderedClips.Single(r => r.ClipId is not null).Seconds,
                        Is.EqualTo(3).Within(1e-9)
                    );
                }
            },
            extra: whole
        );
    }

    [Test]
    public void Two_clips_of_one_page_at_one_time_are_two_frames_and_one_open_page()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        // A page that is asked for twice at once is opened a second time, in a lane of its own, when the machine has the room; here it is not.
        HtmlFrameService.For(provider).MaxLanes = 1;
        HtmlClip a = CreateClip();
        a.ClipId.Value = "a";
        HtmlClip b = CreateClip();
        b.ClipId.Value = "b";

        WithRenderer(
            a,
            provider,
            renderer =>
            {
                RenderFrame(renderer, 1).Dispose();
                RenderFrame(renderer, 1).Dispose();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(provider.Opened, Has.Count.EqualTo(1));
                    Assert.That(
                        provider.RenderedClips.Select(r => r.ClipId),
                        Is.EquivalentTo(new[] { "a", "b" }),
                        "each clip is kept apart, and each frame once"
                    );
                }
            },
            extra: b
        );
    }

    [Test]
    public void The_length_of_the_page_is_not_the_length_of_one_of_its_clips()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlClip clip = CreateClip();
        clip.ClipId.Value = "intro";
        HtmlClip whole = CreateClip();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.HasOriginalDuration(), Is.False);
            Assert.That(whole.HasOriginalDuration(), Is.True);
            Assert.That(
                clip.TryGetOriginalDuration(out _, new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider }),
                Is.False
            );
        }
    }

    [Test]
    public void A_clip_keeps_what_the_page_reported_while_its_frame_was_drawn_until_it_draws_another()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 5,
            WarningsAt = static seconds => seconds < 1 ? ["seek threw: Error: boom"] : [],
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            IReadOnlyList<string> whileItReported = clip.RenderWarnings;
            RenderFrame(renderer, 1.5).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(whileItReported, Is.EqualTo(new[] { "seek threw: Error: boom" }));
                Assert.That(
                    clip.RenderWarnings,
                    Is.Empty,
                    "What the page reported at one time is not what it reported at the next."
                );
                Assert.That(clip.RenderError, Is.Null, "A page that reported something was still drawn.");
            }
        });
    }

    [Test]
    public void A_clip_that_could_not_draw_its_page_has_none_of_what_the_page_reported_before()
    {
        int attempts = 0;
        var provider = new FakeHtmlPageProvider
        {
            Duration = 5,
            WarningsAt = static _ => ["console: the page complains"],
            RenderFailure = (_, _) => ++attempts == 2 ? new HtmlPageException("The renderer stopped.") : null,
        };
        HtmlClip clip = CreateClip();

        WithRenderer(clip, provider, renderer =>
        {
            RenderFrame(renderer, 0.5).Dispose();
            IReadOnlyList<string> beforeFailure = clip.RenderWarnings;
            RenderFrame(renderer, 1).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(beforeFailure, Is.EqualTo(new[] { "console: the page complains" }));
                Assert.That(clip.RenderError, Is.EqualTo("The renderer stopped."));
                Assert.That(
                    clip.RenderWarnings,
                    Is.Empty,
                    "A clip that drew nothing has nothing that the page said of its frame."
                );
            }
        });
    }

    [Test]
    public void A_clip_given_a_frame_from_the_cache_has_what_the_page_reported_when_it_was_drawn()
    {
        var provider = new FakeHtmlPageProvider
        {
            Duration = 5,
            WarningsAt = static _ => ["console: the page complains"],
        };
        HtmlClip first = CreateClip();
        HtmlClip second = CreateClip();

        WithRenderer(
            first,
            provider,
            renderer =>
            {
                RenderFrame(renderer, 0.5).Dispose();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        provider.RenderCount,
                        Is.EqualTo(1),
                        "The second clip is at the same frame, which is kept."
                    );
                    Assert.That(first.RenderWarnings, Is.EqualTo(new[] { "console: the page complains" }));
                    Assert.That(second.RenderWarnings, Is.EqualTo(new[] { "console: the page complains" }));
                }
            },
            extra: second
        );
    }

    private HtmlClip CreateClip() => new() { Source = { Value = HtmlSource.Open(_folder) } };

    private static double OriginalSeconds(HtmlClip clip, DecoderRegistry decoders) =>
        clip.TryGetOriginalDuration(out MediaTime length, decoders) ? length.ToSeconds() : double.NaN;

    private static void WithRenderer(
        HtmlClip clip,
        FakeHtmlPageProvider? provider,
        Action<SceneRenderer> run,
        float renderScale = 1f,
        HtmlClip? extra = null
    )
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Under an application, as in the editor: the clip takes the element's time range only once the tree is attached.
            var project = new Project();
            var application = new BeutlApplication { Projects = { project } };
            var scene = new Scene(FrameWidth, FrameHeight, "HTML");
            project.Items.Add(scene);
            AddElement(scene, clip, 0);
            if (extra is not null)
            {
                AddElement(scene, extra, 1);
            }

            var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
            using var renderer = new SceneRenderer(
                scene,
                new SceneRenderServices(TestFonts.Manager, decoders),
                RenderIntent.Preview,
                renderScale
            );
            run(renderer);
            application.Projects.Clear();
        });
    }

    private static void AddElement(Scene scene, Drawable content, int zIndex)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(ElementStart) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(content);
        scene.Children.Add(element);
    }

    private static Bitmap RenderFrame(SceneRenderer renderer, double localTime)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(ElementStart + localTime)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertNear(Color actual, Color expected, int tolerance = 2)
    {
        Assert.That(
            Math.Abs(actual.A - expected.A) <= tolerance
                && Math.Abs(actual.R - expected.R) <= tolerance
                && Math.Abs(actual.G - expected.G) <= tolerance
                && Math.Abs(actual.B - expected.B) <= tolerance,
            $"Expected {expected} (within {tolerance}) but was {actual}"
        );
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }
}
