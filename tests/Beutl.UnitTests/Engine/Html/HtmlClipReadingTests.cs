using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// A clip whose style reads what is behind it (<c>mix-blend-mode</c>, <c>backdrop-filter</c>) is drawn apart from the clips below it where
/// Beutl has drawn something behind it, and Beutl does what the style says to what it drew. The browser is a fake that draws the clips
/// as boxes and says what their styles are, so the tests count what the page was asked for and look at what the scene shows.
/// </summary>
/// <remarks>
/// The scene is 64 by 48 pixels. A gray rectangle of Beutl's is at the top left (0 to 30 in both directions), under the clips of the page,
/// which are <c>a</c> (red, at the top right), <c>b</c> (green, 20 to 50 in both directions, over the rectangle's corner) and <c>c</c>
/// (white, at the bottom left). The page itself draws nothing.
/// </remarks>
[TestFixture]
public sealed class HtmlClipReadingTests
{
    private const int FrameWidth = 64;
    private const int FrameHeight = 48;

    private static readonly Color s_gray = Color.FromRgb(128, 128, 128);

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-reading-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<html></html>");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void A_run_at_the_bottom_of_the_frame_is_not_asked_what_it_reads()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EqualTo(new[] { "page+a+b+c" }),
                    "nothing is behind the clips, so what the page draws is whole"
                );
                Assert.That(provider.ClipQueries.Select(q => q.Styles), Is.All.False, "the styles are not asked for");
                AssertNear(Pixel(frame, 25, 25), Color.FromRgb(0, 255, 0));
            }
        });
    }

    [Test]
    public void A_clip_that_is_blended_as_a_whole_is_drawn_apart_where_something_is_behind_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b", "c" }),
                    "b is blended with what is behind it, and what is above it is not"
                );
                Assert.That(provider.ClipQueries.Any(q => q.Styles), Is.True);
                // Green over the gray is the product of the two where they overlap, and green where there is nothing to multiply with.
                AssertNear(Pixel(frame, 25, 25), Color.FromRgb(0, 128, 0), "multiplied with the gray");
                AssertNear(Pixel(frame, 40, 40), Color.FromRgb(0, 255, 0), "over nothing");
                AssertNear(Pixel(frame, 5, 5), s_gray, "the gray, where b is not");
                AssertNear(Pixel(frame, 50, 5), Color.FromRgb(255, 0, 0), "a is as the page draws it");
                AssertNear(Pixel(frame, 5, 44), Color.FromRgb(255, 255, 255), "c is as the page draws it");
            }
        });
    }

    [Test]
    public void A_clip_the_page_blends_with_what_is_behind_it_is_the_blend_mode_of_beutl_whichever_the_mode()
    {
        // Screen of the gray and green is 1 - (1 - gray)(1 - green), which in the channels that are not green is the gray itself.
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "screen"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            AssertNear(Pixel(frame, 25, 25), Color.FromRgb(128, 255, 128));
        });
    }

    [Test]
    public void A_clip_with_a_backdrop_filter_starts_a_part_that_takes_the_clips_above_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "blur(2px)"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a", "b+c" }),
                "what is above a clip with a backdrop filter is drawn over the filtered backdrop, so it stays with it"
            );
        });
    }

    [Test]
    public void A_clip_that_reads_what_is_behind_the_page_is_apart_from_the_page_and_the_clips_below_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(a: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page", "a", "b+c" })
            );
        });
    }

    [Test]
    public void A_clip_that_maps_to_nothing_of_beutl_takes_the_clips_above_it_even_where_they_read_too()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"), c: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a", "b+c" }),
                "the page draws both over a copy of what is behind them, and blends c as it says"
            );
        });
    }

    [Test]
    public void A_part_that_the_page_reads_what_is_behind_is_drawn_over_a_picture_of_what_beutl_drew_there()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b+c" })
                );
                Assert.That(
                    provider.RenderedOver,
                    Has.Count.EqualTo(1),
                    "the part that reads is the one draw over a backdrop"
                );
                Assert.That(provider.RenderedOver[0].Parts.ToString(), Is.EqualTo("b+c"));

                // The picture is what Beutl drew under the page, in the pixels of the page: the gray rectangle, and nothing else.
                Bitmap picture = provider.RenderedOver[0].Backdrop;
                Assert.That((picture.Width, picture.Height), Is.EqualTo((FrameWidth, FrameHeight)));
                AssertNear(Pixel(picture, 5, 5), s_gray, "the gray rectangle is in the picture");
                Assert.That(Pixel(picture, 40, 40).A, Is.Zero, "and what is not drawn is not there");

                // What the page makes of it and of the clips is what the scene shows where the page is, and the rest of it is as it was.
                AssertNear(Pixel(frame, 25, 25), Color.FromRgb(0, 255, 0), "the clip over the backdrop");
                AssertNear(Pixel(frame, 5, 5), s_gray, "the backdrop, where no clip is over it");
                AssertNear(Pixel(frame, 5, 44), Color.FromRgb(255, 255, 255), "c is over it too");
                AssertNear(Pixel(frame, 50, 5), Color.FromRgb(255, 0, 0), "a is drawn by the render below, as it was");
                Assert.That(Pixel(frame, 60, 44).A, Is.Zero, "nothing was drawn where nothing was");
            }
        });
    }

    [Test]
    public void A_picture_of_what_is_behind_a_part_is_in_the_place_and_the_density_of_the_page()
    {
        // The clips are half the size of the scene, so that the page is in the middle of it: x from 16 to 48 and y from 12 to 36.
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"), bDraws: false);

        WithScene(
            provider,
            (scene, renderer) =>
            {
                AddGray(scene);
                foreach (HtmlClip clip in AddClips(scene, ("", 1), ("a", 2), ("b", 3)))
                {
                    clip.Width.Value = FrameWidth / 2;
                    clip.Height.Value = FrameHeight / 2;
                }

                using Bitmap frame = RenderFrame(renderer, 1);

                Bitmap picture = provider.RenderedOver.Single().Backdrop;
                using (Assert.EnterMultipleScope())
                {
                    // 32 by 24 pixels of the page at twice the density, which is 64 by 48 of the picture.
                    Assert.That((picture.Width, picture.Height), Is.EqualTo((FrameWidth, FrameHeight)));
                    // The gray rectangle is the scene's 0 to 30, and the page starts at 16: it is the page's first 14 pixels, which are the
                    // picture's first 28 (twice the density).
                    AssertNear(Pixel(picture, 10, 10), s_gray, "the gray, where the page is over it");
                    AssertNear(Pixel(picture, 26, 10), s_gray, "up to its edge");
                    Assert.That(Pixel(picture, 30, 10).A, Is.Zero, "and not past it");
                    Assert.That(Pixel(picture, 10, 40).A, Is.Zero, "nor below it");
                    // The page replaces what is behind it where it is, and leaves the rest as it was.
                    AssertNear(Pixel(frame, 5, 5), s_gray, "the gray outside the page is as it was");
                }
            },
            renderScale: 2f
        );
    }

    [Test]
    public void A_part_that_the_browser_cannot_draw_over_a_backdrop_is_drawn_as_the_page_draws_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"));
        provider.SupportsBackdrop = false;

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EqualTo(new[] { "page+a+b+c" })
                );
                Assert.That(provider.RenderedOver, Is.Empty);
            }
        });
    }

    [Test]
    public void A_page_that_fails_over_a_backdrop_says_so_on_the_clip_and_the_scene_goes_on_without_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"));
        provider.RenderFailure = (_, _) =>
            provider.RenderedOver.Count > 0 ? new InvalidOperationException("the browser stopped") : null;

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            HtmlClip[] clips = AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(clips[2].RenderError, Does.Contain("the browser stopped"));
                AssertNear(Pixel(frame, 5, 5), s_gray, "what was drawn under the part is there");
                AssertNear(Pixel(frame, 50, 5), Color.FromRgb(255, 0, 0), "and the render below the part was not lost");
            }
        });
    }

    [Test]
    public void The_picture_behind_a_part_is_read_again_for_every_frame()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(backdrop: "sepia(1)"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            RenderFrame(renderer, 1).Dispose();
            RenderFrame(renderer, 1).Dispose();
            RenderFrame(renderer, 2).Dispose();

            Assert.That(
                provider.RenderedOver.Select(o => o.Seconds),
                Is.EqualTo(new[] { 1.0, 1.0, 2.0 }),
                "what is under the part is not kept"
            );
        });
    }

    [Test]
    public void A_clip_the_page_does_not_paint_reads_nothing()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "multiply"), bRank: 0);

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { "page+a+b+c" }));
        });
    }

    [Test]
    public void A_style_that_reads_nothing_leaves_the_clips_in_one_render_with_something_behind_them()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style());

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3), ("c", 4));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { "page+a+b+c" }));
        });
    }

    [Test]
    public void A_clip_that_beutl_changes_is_drawn_apart_and_still_reads_what_is_behind_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            HtmlClip[] clips = AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            clips[2].Opacity.Value = 50;
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b" })
                );
                // Half of the multiplied color over the gray, and so a green that is halfway: not the green of the clip itself.
                Color overlap = Pixel(frame, 25, 25);
                Assert.That(overlap.G, Is.InRange(120, 136), $"the gray's green is kept: {overlap}");
                Assert.That(overlap.R, Is.InRange(70, 115), $"the red and the blue are half of the gray: {overlap}");
            }
        });
    }

    [Test]
    public void A_clip_that_beutl_changes_reads_what_the_run_before_it_drew_where_nothing_else_is_behind_that_run()
    {
        // The page and a are one render, with nothing of Beutl's under them. b is drawn apart, since Beutl gives it an opacity, and it
        // multiplies with what is behind it, which is that render: green over red is black, and half of it is half of the red.
        var provider = new FakeHtmlPageProvider
        {
            Duration = 10,
            SupportsClipSets = true,
            SupportsBackdrop = true,
            ClipsAt = _ => new Dictionary<string, HtmlClipPaintInfo>
            {
                ["a"] = new(1),
                ["b"] = new(2, Style(blend: "multiply")),
            },
            DrawParts = (request, _, parts) =>
            {
                var bitmap = new Bitmap(
                    request.Width,
                    request.Height,
                    BitmapColorType.Bgra8888,
                    BitmapAlphaType.Premul,
                    BitmapColorSpace.Srgb
                );
                Span<uint> pixels = bitmap.GetPixelSpan<uint>();
                for (int y = 20; y < Math.Min(50, request.Height); y++)
                {
                    for (int x = 20; x < Math.Min(50, request.Width); x++)
                    {
                        if (parts is not null && parts.Contains("b"))
                        {
                            pixels[(y * request.Width) + x] = 0xFF00FF00;
                        }
                        else if (parts is not null && parts.Contains("a"))
                        {
                            pixels[(y * request.Width) + x] = 0xFFFF0000;
                        }
                    }
                }

                return bitmap;
            },
        };

        WithScene(provider, (scene, renderer) =>
        {
            HtmlClip[] clips = AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            clips[2].Opacity.Value = 50;
            using Bitmap frame = RenderFrame(renderer, 1);

            Color overlap = Pixel(frame, 25, 25);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b" })
                );
                Assert.That(
                    overlap.G,
                    Is.LessThan(20),
                    $"b multiplies with the red, and does not lie over it: {overlap}"
                );
                Assert.That(overlap.R, Is.InRange(170, 205), $"half of the red is left: {overlap}");
            }
        });
    }

    [Test]
    public void A_blend_mode_that_was_set_in_beutl_wins_over_the_one_of_the_page()
    {
        FakeHtmlPageProvider provider = CreateProvider(b: Style(blend: "multiply"));

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            HtmlClip[] clips = AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            clips[2].BlendMode.Value = BlendMode.Screen;
            using Bitmap frame = RenderFrame(renderer, 1);

            AssertNear(
                Pixel(frame, 25, 25),
                Color.FromRgb(128, 255, 128),
                "screen, as the user set it, and not multiply"
            );
        });
    }

    [Test]
    public void A_backdrop_filter_blurs_what_beutl_drew_behind_the_clip_inside_its_box_and_nowhere_else()
    {
        // The gray ends at x = 30. Where the box is, its edge is soft; where the box is not, the edge stays sharp.
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "blur(2px)", box: new Rect(10, 10, 40, 30)),
            bDraws: false
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 31, 20).A, Is.InRange(50, 200), $"soft in the box: {Pixel(frame, 31, 20)}");
                Assert.That(Pixel(frame, 29, 20).A, Is.InRange(120, 250), $"soft in the box: {Pixel(frame, 29, 20)}");
                Assert.That(Pixel(frame, 31, 5).A, Is.Zero, $"sharp outside the box: {Pixel(frame, 31, 5)}");
                AssertNear(Pixel(frame, 29, 5), s_gray, "sharp outside the box");
                AssertNear(Pixel(frame, 5, 20), s_gray, "the gray deep inside is the gray");
            }
        });
    }

    [Test]
    public void The_opacity_beutl_gives_a_clip_fades_its_filtered_backdrop_with_it()
    {
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "blur(2px)", box: new Rect(10, 10, 40, 30)),
            bDraws: false
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            HtmlClip[] clips = AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap whole = RenderFrame(renderer, 1);
            clips[2].Opacity.Value = 50;
            using Bitmap half = RenderFrame(renderer, 1);

            // Outside the gray's edge the filtered backdrop is all that there is: half as opaque as it was.
            int full = Pixel(whole, 31, 20).A;
            int faded = Pixel(half, 31, 20).A;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(full, Is.InRange(50, 200));
                Assert.That(faded, Is.InRange((int)(full * 0.4), (int)(full * 0.6)), $"{faded} of {full}");
            }
        });
    }

    [Test]
    public void A_color_function_of_a_backdrop_filter_works_on_the_values_the_browser_works_on()
    {
        // The browser inverts the encoded 128 into 127; in linear light the same gray would come out as 229.
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "invert(1)", box: new Rect(0, 0, 64, 48)),
            bDraws: false
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            Color inverted = Pixel(frame, 5, 5);
            Assert.That(
                Math.Abs(inverted.R - 127) <= 4 && Math.Abs(inverted.G - 127) <= 4 && Math.Abs(inverted.B - 127) <= 4,
                Is.True,
                $"{inverted}"
            );
        });
    }

    [Test]
    public void A_backdrop_filter_is_not_drawn_where_the_clip_has_nothing_behind_it()
    {
        // Nothing is behind the clips: the page draws what it draws, and a filter of the backdrop has nothing to filter here.
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "blur(2px)", box: new Rect(10, 10, 40, 30)),
            bDraws: false
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            Assert.That(provider.RenderedParts.Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { "page+a+b" }));
            Assert.That(Pixel(frame, 20, 20).A, Is.Zero);
        });
    }

    [TestCase(0f, true, TestName = "A_square_box_filters_its_corner")]
    [TestCase(14f, false, TestName = "The_corner_of_a_rounded_box_is_not_filtered")]
    public void The_corners_of_the_box_are_the_corners_of_the_filter(float radius, bool corner)
    {
        // The gray's right edge is x = 30. The box starts at (26, 20), and its top left corner is cut by the radius: the point (31, 21) is
        // inside the square box and outside the rounded one, and (31, 27) is inside both.
        float[] radii = [radius, radius, radius, radius, radius, radius, radius, radius];
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "blur(2px)", box: new Rect(26, 20, 30, 40), radii: radii),
            bDraws: false
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 31, 27).A, Is.GreaterThan(20), $"filtered inside: {Pixel(frame, 31, 27)}");
                if (corner)
                {
                    Assert.That(
                        Pixel(frame, 31, 21).A,
                        Is.GreaterThan(40),
                        $"filtered in the corner: {Pixel(frame, 31, 21)}"
                    );
                }
                else
                {
                    Assert.That(
                        Pixel(frame, 31, 21).A,
                        Is.LessThan(8),
                        $"not filtered outside the corner: {Pixel(frame, 31, 21)}"
                    );
                }
            }
        });
    }

    [Test]
    public void A_backdrop_filter_and_a_blend_mode_on_one_clip_are_both_done()
    {
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(blend: "multiply", backdrop: "brightness(0)", box: new Rect(20, 20, 30, 30))
        );

        WithScene(provider, (scene, renderer) =>
        {
            AddGray(scene);
            AddClips(scene, ("", 1), ("a", 2), ("b", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            // The backdrop is black where there was something, so the green multiplied with it is black; where there was nothing the
            // backdrop stays nothing, and the clip's green is over it as it is.
            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(frame, 25, 25), Color.FromRgb(0, 0, 0), "multiplied with the dimmed gray");
                AssertNear(Pixel(frame, 40, 40), Color.FromRgb(0, 255, 0), "over nothing");
                AssertNear(Pixel(frame, 5, 5), s_gray, "the gray outside of the box");
            }
        });
    }

    [Test]
    public void A_clip_that_is_drawn_at_a_greater_density_reads_the_same_area()
    {
        FakeHtmlPageProvider provider = CreateProvider(
            b: Style(backdrop: "blur(2px)", box: new Rect(10, 10, 40, 30)),
            bDraws: false
        );

        WithScene(
            provider,
            (scene, renderer) =>
            {
                AddGray(scene);
                AddClips(scene, ("", 1), ("a", 2), ("b", 3));
                using Bitmap frame = RenderFrame(renderer, 1);

                // The scene is twice as large in pixels: the gray's edge is at x = 60, and the box starts at y = 20.
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(frame.Width, Is.EqualTo(FrameWidth * 2));
                    Assert.That(
                        Pixel(frame, 62, 40).A,
                        Is.InRange(50, 200),
                        $"soft in the box: {Pixel(frame, 62, 40)}"
                    );
                    Assert.That(Pixel(frame, 62, 10).A, Is.Zero, $"sharp outside the box: {Pixel(frame, 62, 10)}");
                }
            },
            renderScale: 2f
        );
    }

    private FakeHtmlPageProvider CreateProvider(
        HtmlClipStyle? a = null,
        HtmlClipStyle? b = null,
        HtmlClipStyle? c = null,
        int bRank = 2,
        bool bDraws = true
    ) =>
        new()
        {
            Duration = 10,
            SupportsClipSets = true,
            SupportsBackdrop = true,
            ClipsAt = _ => new Dictionary<string, HtmlClipPaintInfo>
            {
                ["a"] = new(1, a),
                ["b"] = new(bRank, b),
                ["c"] = new(3, c),
            },
            DrawParts = (request, _, parts) => DrawPage(request, parts, bDraws),
        };

    private static HtmlClipStyle Style(
        string blend = "normal",
        string backdrop = "",
        Rect? box = null,
        IReadOnlyList<float>? radii = null
    ) =>
        new(
            blend,
            backdrop,
            1,
            box ?? new Rect(20, 20, 30, 30),
            radii is null ? [0, 0, 0, 0, 0, 0, 0, 0] : radii.Select(static r => (double)r).ToArray(),
            StackingContext: false,
            BackdropRoot: false,
            ShapedBox: false,
            DescendantBlend: false,
            DescendantBackdrop: false
        );

    // The clips of the page as boxes: a red one at the top right, a green one over the corner of the gray, and a white one at the bottom
    // left. What the request leaves out is not drawn, and the page itself draws nothing.
    private static Bitmap DrawPage(HtmlPageRequest request, HtmlClipSet? parts, bool drawB)
    {
        int width = (int)Math.Round(request.Width * request.DeviceScaleFactor);
        int height = (int)Math.Round(request.Height * request.DeviceScaleFactor);
        float scale = request.DeviceScaleFactor;
        var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        var pixels = new uint[width * height];

        void Box(int x, int y, int w, int h, uint color)
        {
            for (int row = (int)(y * scale); row < Math.Min((int)((y + h) * scale), height); row++)
            {
                for (int column = (int)(x * scale); column < Math.Min((int)((x + w) * scale), width); column++)
                {
                    pixels[(row * width) + column] = color;
                }
            }
        }

        if (parts is null || parts.Contains("a"))
        {
            Box(44, 0, 20, 20, 0xFFFF0000);
        }

        if (drawB && (parts is null || parts.Contains("b")))
        {
            Box(20, 20, 30, 30, 0xFF00FF00);
        }

        if (parts is null || parts.Contains("c"))
        {
            Box(0, 34, 12, 12, 0xFFFFFFFF);
        }

        pixels.CopyTo(bitmap.GetPixelSpan<uint>());
        return bitmap;
    }

    // The gray rectangle of Beutl's, which every clip of the page is over.
    private static void AddGray(Scene scene) =>
        AddElement(
            scene,
            new RectShape
            {
                Width = { Value = 30 },
                Height = { Value = 30 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = new SolidColorBrush(s_gray) },
            },
            0
        );

    private HtmlClip[] AddClips(Scene scene, params (string ClipId, int ZIndex)[] clips)
    {
        var added = new HtmlClip[clips.Length];
        for (int i = 0; i < clips.Length; i++)
        {
            added[i] = new HtmlClip
            {
                Source = { Value = HtmlSource.Open(_folder) },
                ClipId = { Value = clips[i].ClipId },
            };
            AddElement(scene, added[i], clips[i].ZIndex);
        }

        return added;
    }

    private static Element AddElement(
        Scene scene,
        EngineObject content,
        int zIndex,
        double start = 0,
        double length = 4
    )
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(content);
        scene.Children.Add(element);
        return element;
    }

    private static void WithScene(
        FakeHtmlPageProvider provider,
        Action<Scene, SceneRenderer> run,
        float renderScale = 1f
    )
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Under an application, as in the editor: an object takes the element's time range only once the tree is attached.
            var project = new Project();
            var application = new BeutlApplication { Projects = { project } };
            var scene = new Scene(FrameWidth, FrameHeight, "HTML");
            project.Items.Add(scene);
            var decoders = new DecoderRegistry(new ExtensionConfig()) { HtmlPages = provider };
            using var renderer = new SceneRenderer(
                scene,
                new SceneRenderServices(TestFonts.Manager, decoders),
                RenderIntent.Preview,
                renderScale
            );
            run(scene, renderer);
            application.Projects.Clear();
        });
    }

    private static Bitmap RenderFrame(SceneRenderer renderer, double seconds)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(seconds)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }

    // The scene composes in linear light and converts back, which leaves the colors a step off.
    private static void AssertNear(Color actual, Color expected, string? message = null, int tolerance = 4)
    {
        Assert.That(
            Math.Abs(actual.A - expected.A) <= tolerance
                && Math.Abs(actual.R - expected.R) <= tolerance
                && Math.Abs(actual.G - expected.G) <= tolerance
                && Math.Abs(actual.B - expected.B) <= tolerance,
            $"Expected {expected} (within {tolerance}) but was {actual}. {message}"
        );
    }
}
