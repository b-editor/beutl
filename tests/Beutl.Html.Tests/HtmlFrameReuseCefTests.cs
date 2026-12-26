using System.Globalization;
using System.Text;
using Beutl.Media.Html;

namespace Beutl.Html.Tests;

/// <summary>
/// A real browser says whether a page is as it was when it drew a frame: for a page that does not move it is, for one whose seek puts
/// another picture on the screen it is not, however the seek does it. A frame that is taken for the one before must be the picture the page
/// would have drawn, so each of these draws every time as well, and compares: a page that was taken for what it was not is a frozen
/// frame.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlFrameReuseCefTests
{
    private const string Page = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <style>
          html, body { margin: 0; background: transparent; }
          #root { position: relative; width: 200px; height: 100px; background: #123; }
          #box { position: absolute; left: 0; top: 20px; width: 40px; height: 40px; background: #f80; }
          #box.a { background: #f00; }
          #box.b { background: #00f; }
          #txt { position: absolute; left: 100px; top: 5px; font: 20px sans-serif; color: #fff; }
          #scroller { position: absolute; left: 100px; top: 35px; width: 90px; height: 50px; overflow: hidden; }
          #scroller div { height: 400px; background: linear-gradient(#f00, #00f); }
          #svg { position: absolute; left: 150px; top: 60px; }
          #field { position: absolute; left: 10px; top: 70px; width: 60px; border: 0; background: #888; font: 12px sans-serif; }
          #canvas { position: absolute; left: 50px; top: 60px; }
          #sway { left: var(--x, 0px); }
          #box2 { position: absolute; left: 0; top: 70px; width: 20px; height: 20px; background: #0f0; }
          /* Where pictures are named and not drawn: what these cases are about is whether a page that names them can be told. */
          #ghost { display: none; }
          @keyframes slide { from { left: 0; } to { left: 100px; } }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="200" data-height="100">
          <div id="box" data-start="0" data-duration="10"></div>
          <div id="box2"></div>
          <div id="ghost"></div>
          <div id="txt" data-start="0" data-duration="10">x</div>
          <div id="scroller"><div></div></div>
          <svg id="svg" width="40" height="30"><rect id="rect" x="0" y="0" width="10" height="10" fill="#0f0"/></svg>
          <input id="field" value="a">
        </div>
        <script>
          (function () {
            var mode = window.__hyperframes.getVariables().mode || 'static';
            var box = document.getElementById('box');
            var txt = document.getElementById('txt');
            var scroller = document.getElementById('scroller');
            var rect = document.getElementById('rect');
            var field = document.getElementById('field');
            var root = document.getElementById('root');
            var sheet = document.styleSheets[0];
            var boxRule = null;
            for (var i = 0; i < sheet.cssRules.length; i++) if (sheet.cssRules[i].selectorText === '#box') boxRule = sheet.cssRules[i];
            var animation = null;
            var context = null;
            if (mode === 'waapi') {
              animation = box.animate([{ left: '0px' }, { left: '100px' }], { duration: 1000, fill: 'both' });
              animation.pause();
            }
            if (mode === 'variable') box.style.left = 'var(--x, 0px)';
            if (mode === 'canvas') {
              var canvas = document.createElement('canvas');
              canvas.id = 'canvas';
              canvas.width = 50;
              canvas.height = 30;
              root.appendChild(canvas);
              context = canvas.getContext('2d');
              context.fillStyle = '#ff0';
            }
            if (mode === 'running') box.style.animation = 'slide 2s linear infinite';
            if (mode === 'smil') {
              var animate = document.createElementNS('http://www.w3.org/2000/svg', 'animate');
              animate.setAttribute('attributeName', 'x');
              animate.setAttribute('from', '0');
              animate.setAttribute('to', '20');
              animate.setAttribute('dur', '2s');
              animate.setAttribute('repeatCount', 'indefinite');
              rect.appendChild(animate);
            }
            if (mode === 'video') root.appendChild(document.createElement('video'));
            if (mode === 'shadow') {
              // A closed tree is not found by looking at the elements, only by being there when it is made.
              var host = document.createElement('div');
              host.style.cssText = 'position:absolute;left:60px;top:5px';
              host.attachShadow({ mode: 'closed' }).innerHTML = '<b style="color:#fff">x</b>';
              root.appendChild(host);
            }
            var late = null;
            if (mode === 'delayed') box.style.animation = 'slide 0.2s linear 0.3s forwards';
            if (mode === 'raf') {
              var n = 0;
              (function loop() { box.style.left = (n++ % 100) + 'px'; requestAnimationFrame(loop); })();
            }
            // A long interval does not tick during the test, so the probe cannot rely on observing a write.
            if (mode === 'slowTimer' || mode === 'cancelledTimer') {
              var interval = setInterval(function () { box.style.left = '1px'; }, 60000);
              if (mode === 'cancelledTimer') clearTimeout(interval);
            }
            if (mode === 'timer') {
              var k = 0;
              setInterval(function () { box.style.left = (k++ % 100) + 'px'; }, 4);
            }
            if (mode === 'observer') {
              new ResizeObserver(function () { }).observe(box);
            }
            // A picture that can move, whichever way the page names it. None moves by itself: the src of an <img> is given the still picture of
            // the time, and any other holds the first one.
            var ghost = document.getElementById('ghost');
            var picture = function (html) { ghost.insertAdjacentHTML('beforeend', html); };
            var sheetOf = function (css, media) {
              var style = document.createElement('style');
              if (media) style.media = media;
              style.textContent = css;
              document.head.appendChild(style);
              return style;
            };
            if (mode === 'webp') picture('<img src="anim.webp" width="40" height="40">');
            if (mode === 'shown') root.insertAdjacentHTML('beforeend', '<img src="anim.webp" width="40" height="40" style="position:absolute;left:60px;top:40px">');
            if (mode === 'avif') picture('<img src="still.avif" width="40" height="40">');
            if (mode === 'srcset') picture('<img srcset="anim.webp 1x" width="40" height="40">');
            if (mode === 'picture') picture('<picture><source srcset="anim.webp" type="image/webp"><img src="still.png" width="40" height="40"></picture>');
            if (mode === 'svgimage') document.getElementById('svg').insertAdjacentHTML('beforeend', '<image href="anim.webp" x="10" y="10" width="20" height="20" display="none"/>');
            if (mode === 'cssurl') sheetOf('#ghost { background-image: url(anim.webp); }');
            if (mode === 'inlineurl') ghost.style.backgroundImage = 'url(anim.webp)';
            if (mode === 'importurl') sheetOf('@import url("nested.css");');
            // A style sheet that a script turns on and off changes no rule and no node.
            var toggled = null;
            if (mode === 'disabled') { toggled = sheetOf('#box { background: #00f !important; }'); toggled.sheet.disabled = true; }
            if (mode === 'media') toggled = sheetOf('#box { background: #00f !important; }', 'not all');
            // An animation whose keyframes or whose target change keeps its progress.
            var moving = null;
            var box2 = document.getElementById('box2');
            if (mode === 'keyframes' || mode === 'target') {
              moving = box.animate([{ left: '0px' }, { left: '100px' }], { duration: 1000, fill: 'both' });
              moving.pause();
              moving.currentTime = 500;
            }
            // Many animations that a script made: their keyframes are read for each, and a page with more than a few is not told.
            if (mode === 'many') {
              for (var q = 0; q < 70; q++) {
                var one = box2.animate([{ opacity: 1 }, { opacity: 0.5 }], { duration: 1000, fill: 'both' });
                one.pause();
                one.currentTime = 100;
              }
            }
            // A page whose seek stores the time and whose loop of animation frames puts it in the document.
            var stored = 0;
            if (mode === 'loop') (function loop() { box.style.left = stored + 'px'; requestAnimationFrame(loop); })();
            window.__hf = {
              duration: 10,
              seek: function (t) {
                switch (mode) {
                  case 'hold': box.style.left = Math.min(t, 1) * 100 + 'px'; break;
                  case 'throws': if (t > 0.5) throw new Error('seek went wrong'); break;
                  case 'style': box.style.left = (t * 30) + 'px'; break;
                  case 'text': txt.textContent = 'T' + Math.floor(t * 10); break;
                  case 'class': box.className = Math.floor(t) % 2 ? 'b' : 'a'; break;
                  case 'variable': root.style.setProperty('--x', (t * 30) + 'px'); break;
                  case 'cssom': boxRule.style.left = (t * 30) + 'px'; break;
                  case 'insert': sheet.insertRule('#box { left: ' + (t * 30) + 'px; }', sheet.cssRules.length); break;
                  case 'waapi': animation.currentTime = Math.min(t, 1) * 1000; break;
                  case 'canvas': context.clearRect(0, 0, 50, 30); context.fillRect((t * 40) % 40, 0, 10, 10); break;
                  case 'scroll': scroller.scrollTop = t * 60; break;
                  case 'svg': rect.setAttribute('x', String(t * 20)); break;
                  case 'input': field.value = 'v' + Math.floor(t * 10); break;
                  case 'deferred': requestAnimationFrame(function () { box.style.left = (Math.min(t, 1) * 100) + 'px'; }); break;
                  case 'disabled': toggled.sheet.disabled = !(t >= 0.25); break;
                  case 'media': toggled.sheet.media.mediaText = t >= 0.25 ? 'all' : 'not all'; break;
                  case 'keyframes': if (t >= 0.15) moving.effect.setKeyframes([{ left: '0px' }, { left: '20px' }]); break;
                  case 'target': if (t >= 0.15) moving.effect.target = box2; break;
                  case 'loop': stored = t < 1.3 ? Math.min(t, 1) * 100 : (t - 0.3) * 100; break;
                  case 'shadowlate':
                    if (t > 0.1 && late === null) {
                      late = document.createElement('div');
                      late.style.cssText = 'position:absolute;left:60px;top:5px';
                      late.attachShadow({ mode: 'open' }).innerHTML = '<b style="color:#fff">x</b>';
                      root.appendChild(late);
                    }
                    break;
                }
              }
            };
          })();
        </script>
        </body>
        </html>
        """;

    /// <param name="Mode">What the page's seek does.</param>
    /// <param name="Times">The times the page is drawn at, in turn.</param>
    /// <param name="Unchanged">How many of the frames after the first are the frame before, as the page puts it.</param>
    /// <param name="OwnClock">
    /// The page changes by itself, or may, so no two draws of it are the same picture and there is nothing to compare with; every frame of it
    /// must be drawn.
    /// </param>
    /// <param name="Selected">What is drawn is the box alone, which the worker does by hiding the rest with a style of its own.</param>
    public sealed record Case(string Mode, double[] Times, int Unchanged, bool OwnClock = false, bool Selected = false)
    {
        public override string ToString() =>
            $"{Mode}{(Selected ? ", the box alone" : "")} ({Unchanged} of {Times.Length - 1} as it was)";
    }

    public static IEnumerable<Case> Cases()
    {
        double[] each = [0, 0.1, 0.2, 0.3, 0.4, 0.5];
        // A page that does not move, and one that moves and then holds, as a title does.
        yield return new Case("static", [0, 0.2, 0.4, 0.6, 0.8, 1], 5);
        yield return new Case("hold", [0, 0.5, 1, 1.2, 1.4, 1.6], 3);
        yield return new Case("waapi", [0, 0.5, 1, 1.2, 1.4, 1.6], 3);
        // A seek that throws changes nothing on the page, and what it reports belongs to the frame of its time: the frames from there on are
        // drawn, though the page is as it was, and the ones before it are not.
        yield return new Case("throws", [0, 0.2, 0.4, 0.6, 0.8, 1], 2);
        // A write that is the same as the one before does not change a page, and one that is not does, for what the page writes to.
        yield return new Case("text", [0, 0.02, 0.04, 0.06, 0.08, 0.10, 0.12], 5);
        yield return new Case("class", [0, 0.5, 1, 1.5, 2], 2);
        // Some of the clips of the page, with the others hidden by a style that the worker writes again for every frame.
        yield return new Case("static", [0, 0.2, 0.4, 0.6, 0.8, 1], 5, Selected: true);
        yield return new Case("hold", [0, 0.5, 1, 1.2, 1.4, 1.6], 3, Selected: true);
        yield return new Case("style", [0, 0.1, 0.2, 0.3, 0.4, 0.5], 0, Selected: true);
        yield return new Case("style", each, 0);
        yield return new Case("variable", each, 0);
        yield return new Case("cssom", each, 0);
        yield return new Case("insert", each, 0);
        yield return new Case("scroll", each, 0);
        yield return new Case("svg", each, 0);
        yield return new Case("input", each, 0);
        // A page that draws what it holds in its own way is drawn for every time, though it is the same picture where it holds.
        yield return new Case("canvas", [0, 0.1, 0.1, 0.2], 0);
        yield return new Case("deferred", [0, 0.5, 1, 1.2, 1.4], 0);
        yield return new Case("video", [0, 0.2, 0.4], 0);
        yield return new Case("shadow", [0, 0.2, 0.4], 0);
        yield return new Case("shadowlate", [0, 0.2, 0.4, 0.6], 0);
        yield return new Case("observer", [0, 0.2, 0.4], 0);
        // A page with a clock of its own.
        // A style sheet that is turned off, a media query that is changed, keyframes that are replaced, a target that is moved: the state
        // that a rule or a node or a progress does not hold.
        yield return new Case("disabled", [0, 0.1, 0.2, 0.3, 0.4], 3);
        yield return new Case("media", [0, 0.1, 0.2, 0.3, 0.4], 3);
        yield return new Case("keyframes", [0, 0.1, 0.2, 0.3, 0.4], 3);
        yield return new Case("target", [0, 0.1, 0.2, 0.3], 2);
        // A loop of animation frames that puts the time that the seek stored into the document: moving, holding, moving again.
        yield return new Case("loop", [0, 0.5, 1, 1.1, 1.2, 1.4, 1.6], 0);
        // A picture that moves in the src of an <img> (two of 50 ms) is a still one of the time, so the page is as it was while that one stays.
        yield return new Case("webp", [0, 0.2, 0.4], 2);
        yield return new Case("shown", [0, 0.02, 0.06, 0.08, 0.1], 2);
        // A picture that can move, named in every other way a page can name one, holds its first picture, so the page is as it was.
        foreach (string mode in new[] { "avif", "srcset", "picture", "svgimage", "cssurl", "inlineurl", "importurl" })
        {
            yield return new Case(mode, [0, 0.2, 0.4], 2);
        }

        yield return new Case("many", [0, 0.2, 0.4], 0, OwnClock: true);
        yield return new Case("running", [0, 0.2, 0.4], 0, OwnClock: true);
        // An animation that has not begun yet looks the same at every frame, until the clock of the page reaches it, and the clock of the
        // page runs only while it is drawn: a page that is not drawn for that would never get there.
        yield return new Case("delayed", [0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 1], 0, OwnClock: true);
        yield return new Case("smil", [0, 0.2, 0.4], 0, OwnClock: true);
        yield return new Case("raf", [0, 0.2, 0.4, 0.6], 0, OwnClock: true);
        yield return new Case("cancelledTimer", [0, 0.2, 0.4, 0.6], 3);
        yield return new Case("slowTimer", [0, 0.2, 0.4, 0.6], 0, OwnClock: true);
        yield return new Case("timer", [0, 0.2, 0.4, 0.6], 0, OwnClock: true);
    }

    private HtmlWorkerProcess _process = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _folder = Path.Combine(Path.GetTempPath(), "bhr-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), Page);
        // Two frames of 50 ms, red and blue, that go on for ever; a still picture of each of two kinds; a sheet that is imported.
        File.WriteAllBytes(Path.Combine(_folder, "anim.webp"), Convert.FromBase64String(AnimatedWebp));
        File.WriteAllBytes(Path.Combine(_folder, "still.avif"), Convert.FromBase64String(StillAvif));
        File.WriteAllBytes(Path.Combine(_folder, "still.png"), Convert.FromBase64String(StillPng));
        File.WriteAllText(Path.Combine(_folder, "nested.css"), "#ghost { background-image: url(anim.webp); }");
    }

    private const string AnimatedWebp =
        "UklGRoQAAABXRUJQVlA4WAoAAAACAAAAJwAAJwAAQU5JTQYAAAAAAAAAAABBTk1GKAAAAAAAAAAAACcAACcAADIAAAJWUDhMDwAAAC8nwAkABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAACcAACcAADIAAABWUDhMDwAAAC8nwAkABxDR//4HIqL/AQA=";

    private const string StillAvif =
        "AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAAD5bWV0YQAAAAAAAAAvaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAFBpY3R1cmVIYW5kbGVyAAAAAA5waXRtAAAAAAABAAAAHmlsb2MAAAAARAAAAQABAAAAAQAAASEAAAAlAAAAKGlpbmYAAAAAAAEAAAAaaW5mZQIAAAAAAQAAYXYwMUNvbG9yAAAAAGppcHJwAAAAS2lwY28AAAAUaXNwZQAAAAAAAABAAAAAQAAAABBwaXhpAAAAAAMICAgAAAAMYXYxQ4EADAAAAAATY29scm5jbHgAAgACAAIAAAAAF2lwbWEAAAAAAAAAAQABBAECgwQAAAAtbWRhdAoLAgAABVV//Gr5gEAyFhAAugIIIEEBAAAIAJXR4n6sTNigKMA=";

    private const string StillPng =
        "iVBORw0KGgoAAAANSUhEUgAAACgAAAAoCAIAAAADnC86AAAAL0lEQVR4nO3NAQ0AAAgDoGv/EEY1hpuDAlQmJ/qmFYvFYrFYLBaLxWKxWCwW/4wX17oA8HNPdUcAAAAASUVORK5CYII=";

    [TearDown]
    public void TearDown()
    {
        _process?.Dispose();
        if (_folder is not null && Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private Task<HtmlPage> OpenAsync(string mode) =>
        new HtmlWorkerClient(_process).OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = _folder,
                Width = 200,
                Height = 100,
                VariablesJson = $$"""{"mode":"{{mode}}"}""",
            }
        );

    [TestCaseSource(nameof(Cases))]
    public async Task A_frame_is_the_one_before_where_the_page_says_so_and_is_what_the_page_draws_either_way(Case sweep)
    {
        await using HtmlPage page = await OpenAsync(sweep.Mode);
        await using HtmlPage reference = await OpenAsync(sweep.Mode);

        HtmlClipSet? parts = sweep.Selected ? HtmlClipSet.Create(false, ["box"]) : null;
        Task<HtmlPageFrame> Draw(HtmlPage from, double at) =>
            parts is null
                ? from.RenderAsync(at, null, (string?)null, CancellationToken.None)
                : from.RenderAsync(at, null, parts, CancellationToken.None);

        HtmlPageFrame? held = null;
        HtmlPageFrame? previousReference = null;
        int unchanged = 0;
        var log = new StringBuilder();
        try
        {
            foreach (double seconds in sweep.Times)
            {
                HtmlPageFrame? drawn = held is null
                    ? await Draw(page, seconds)
                    : await page.RenderIfChangedAsync(
                        seconds,
                        null,
                        parts,
                        requirePixels: true,
                        held.Stamp,
                        CancellationToken.None
                    );
                if (drawn is null)
                {
                    unchanged++;
                }
                else
                {
                    held?.Dispose();
                    held = drawn;
                }

                // What the page draws at that time, drawn without being asked whether it changed.
                HtmlPageFrame expected = await Draw(reference, seconds);
                bool same = held!.Pixels.Span.SequenceEqual(expected.Pixels.Span);
                bool moved =
                    previousReference is not null && !previousReference.Pixels.Span.SequenceEqual(expected.Pixels.Span);
                log.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"t={seconds}: {(drawn is null ? "as it was" : "drawn")}, shown frame {(same ? "is" : "is NOT")} the page's, {(moved ? "moved" : "did not move")} since the frame before {string.Join("; ", drawn?.Warnings ?? [])}"
                );
                if (!sweep.OwnClock)
                {
                    Assert.That(
                        same,
                        Is.True,
                        $"{sweep.Mode} at {seconds}: a frame that was taken for the one before is not the page's picture.\n{log}"
                    );
                }
                else
                {
                    Assert.That(
                        drawn,
                        Is.Not.Null,
                        $"{sweep.Mode} at {seconds}: a page with a clock of its own is drawn every time.\n{log}"
                    );
                }

                previousReference?.Dispose();
                previousReference = expected;
            }
        }
        finally
        {
            held?.Dispose();
            previousReference?.Dispose();
        }

        Assert.That(
            unchanged,
            Is.EqualTo(sweep.Unchanged),
            $"{sweep.Mode}: how many frames were taken for the one before\n{log}"
        );
    }

    [Test]
    public async Task A_page_that_is_as_it_was_but_reported_something_at_the_time_draws_the_frame_that_says_it()
    {
        await using HtmlPage page = await OpenAsync("throws");
        using HtmlPageFrame first = await page.RenderAsync(0.2, null, (string?)null, CancellationToken.None);

        HtmlPageFrame? quiet = await page.RenderIfChangedAsync(
            0.4,
            null,
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        HtmlPageFrame? reported = await page.RenderIfChangedAsync(
            0.8,
            null,
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        using (reported)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Stamp, Is.Not.Zero, "the page can be told, which is what the rest depends on");
                Assert.That(first.Warnings, Is.Empty);
                Assert.That(quiet, Is.Null, "nothing was reported at 0.4, and the page is as it was");
                Assert.That(
                    reported,
                    Is.Not.Null,
                    "the frame of 0.8 is the one that carries what the page reported at 0.8"
                );
                Assert.That(reported!.Warnings, Has.Some.Contain("seek went wrong"));
            }
        }
    }

    // The page holds still and throws the first time it is put at a time, and not the second: the answer that says "as it was" is the one
    // that has the report, and the draw that follows it has none. The frame says it all the same.
    [Test]
    public async Task A_page_that_reports_once_at_a_time_still_says_it_when_it_is_drawn_again()
    {
        await using HtmlPage page = await new HtmlWorkerClient(_process).OpenPageAsync(
            new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder("throws-once"),
                Width = 200,
                Height = 100,
            }
        );
        using HtmlPageFrame first = await page.RenderAsync(0.2, null, (string?)null, CancellationToken.None);

        HtmlPageFrame? reported = await page.RenderIfChangedAsync(
            0.8,
            null,
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        // Without being asked whether it changed, the page at the same time throws no more: that is what the report of the frame above stands on.
        using HtmlPageFrame again = await page.RenderAsync(0.8, null, (string?)null, CancellationToken.None);
        using (reported)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Stamp, Is.Not.Zero, "the page can be told");
                Assert.That(again.Warnings, Is.Empty, "the page reports once at a time");
                Assert.That(reported, Is.Not.Null, "the frame of 0.8 is the one that carries the report");
                Assert.That(reported!.Warnings, Has.Some.Contain("seek went wrong"));
            }
        }
    }

    [Test]
    public async Task A_page_that_is_asked_about_a_frame_that_another_part_drew_draws_its_own()
    {
        await using HtmlPage page = await OpenAsync("static");
        using HtmlPageFrame whole = await page.RenderAsync(0, null, (string?)null, CancellationToken.None);

        // The stamp of a frame is the frame of one set of parts: a render of the page without its clips is another picture, even where the
        // page is as it was.
        HtmlPageFrame? other = await page.RenderIfChangedAsync(
            0.2,
            null,
            HtmlClipSet.PageOnly,
            requirePixels: true,
            whole.Stamp,
            CancellationToken.None
        );
        using (other)
        {
            Assert.That(other, Is.Not.Null);
        }

        // The whole page again, against the stamp that is its own, is as it was.
        HtmlPageFrame? again = await page.RenderIfChangedAsync(
            0.4,
            null,
            null,
            requirePixels: true,
            whole.Stamp,
            CancellationToken.None
        );
        Assert.That(again, Is.Null);
    }

    [Test]
    public async Task Parts_that_one_tab_draws_in_turn_are_each_as_they_were()
    {
        await using HtmlPage page = await OpenAsync("static");
        HtmlClipSet box = HtmlClipSet.Create(false, ["box"]);
        HtmlClipSet text = HtmlClipSet.Create(false, ["txt"]);
        using HtmlPageFrame boxFrame = await page.RenderAsync(0, null, box, CancellationToken.None);
        using HtmlPageFrame textFrame = await page.RenderAsync(0, null, text, CancellationToken.None);

        // What hides the clips that are not drawn is different for each part, and is not a change of the page.
        for (int round = 1; round <= 3; round++)
        {
            HtmlPageFrame? boxAgain = await page.RenderIfChangedAsync(
                round * 0.1,
                null,
                box,
                requirePixels: true,
                boxFrame.Stamp,
                CancellationToken.None
            );
            HtmlPageFrame? textAgain = await page.RenderIfChangedAsync(
                round * 0.1,
                null,
                text,
                requirePixels: true,
                textFrame.Stamp,
                CancellationToken.None
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(boxAgain, Is.Null, $"the box, round {round}");
                Assert.That(textAgain, Is.Null, $"the text, round {round}");
            }
        }
    }

    [Test]
    public async Task A_frame_is_drawn_when_the_stamp_is_not_the_last_one_of_its_parts()
    {
        await using HtmlPage page = await OpenAsync("static");
        using HtmlPageFrame first = await page.RenderAsync(0, null, (string?)null, CancellationToken.None);
        using HtmlPageFrame second = await page.RenderAsync(0.1, null, (string?)null, CancellationToken.None);

        // The stamp of the first frame names a picture that the page drew before the second, so the second is the one that is as it was.
        HtmlPageFrame? stale = await page.RenderIfChangedAsync(
            0.2,
            null,
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        using (stale)
        {
            Assert.That(
                stale,
                Is.Not.Null,
                "the frame that this stamp names is not the last one the page drew of these parts"
            );
        }

        HtmlPageFrame? latest = await page.RenderIfChangedAsync(
            0.3,
            null,
            null,
            requirePixels: true,
            stale!.Stamp,
            CancellationToken.None
        );
        Assert.That(latest, Is.Null);
    }

    [Test]
    public async Task A_page_that_was_loaded_again_is_not_the_page_that_a_stamp_names()
    {
        await using HtmlPage page = await OpenAsync("static");
        using HtmlPageFrame first = await page.RenderAsync(0, null, (string?)null, CancellationToken.None);

        // Other variables load the page again: a new document, whose state is not the one that the stamp was given for.
        using HtmlPageFrame other = await page.RenderAsync(
            0.1,
            """{"mode":"static","x":1}""",
            (string?)null,
            CancellationToken.None
        );
        HtmlPageFrame? stale = await page.RenderIfChangedAsync(
            0.2,
            """{"mode":"static","x":1}""",
            null,
            requirePixels: true,
            first.Stamp,
            CancellationToken.None
        );
        using (stale)
        {
            Assert.That(stale, Is.Not.Null);
        }
    }
}
