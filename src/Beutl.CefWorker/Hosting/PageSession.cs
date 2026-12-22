using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Beutl.CefWorker.Interop;
using SkiaSharp;

namespace Beutl.CefWorker.Hosting;

/// <summary>What a page is opened with.</summary>
internal sealed record PageOptions(
    string RootDirectory,
    string EntryFile,
    int Width,
    int Height,
    float DeviceScaleFactor,
    string? VariablesJson,
    TimeSpan ReadyTimeout,
    TimeSpan FrameTimeout,
    bool SharedTextures = false);

/// <summary>What opening a page learned about it.</summary>
internal sealed record PageInfo(
    bool HasFrameContract,
    double? Duration,
    string? DeclarationsJson,
    IReadOnlyList<string> Warnings,
    double LoadMilliseconds,
    string? SharedTextureKind = null);

/// <summary>The parts of a composition's page that a render draws: its clips by <c>id</c>, and the page without its clips.</summary>
internal sealed record ClipSelection(bool IncludePage, IReadOnlyList<string> ClipIds)
{
    /// <summary>What a clip id of a request that names one part stands for: empty is the page alone, null is the whole page.</summary>
    public static ClipSelection? FromClipId(string? clipId)
        => clipId is null ? null : clipId.Length == 0 ? new ClipSelection(true, []) : new ClipSelection(false, [clipId]);
}

/// <summary>What the page says of one top-level timed clip.</summary>
/// <param name="Id">The <c>id</c> of the clip.</param>
/// <param name="PaintOrder">
/// Where the browser paints the clip among the clips it paints: 1 for the lowest, and a greater one is above. 0 for a clip that the page
/// has and that paints nothing, such as one that is not displayed or is hidden.
/// </param>
/// <param name="StackingContext">Whether the clip's element is a stacking context, which the snapshot says.</param>
/// <param name="Style">What the clip's style does to what is behind it, when the query asked for it and the element is there.</param>
internal sealed record PageClipFact(string Id, int PaintOrder, bool StackingContext = false, PageClipStyle? Style = null);

/// <summary>
/// What the style of a clip says about what is behind it, as the browser computes it after the seek. See <c>HtmlClipFact</c> for what each
/// field is.
/// </summary>
internal sealed record PageClipStyle(
    string MixBlendMode,
    string BackdropFilter,
    double Opacity,
    double[] Box,
    double[] Radii,
    bool BackdropRoot,
    bool ShapedBox,
    bool DescendantBlend,
    bool DescendantBackdrop);
/// <summary>Where the browser laid out one element of a page, and what it does to it that a timeline cannot do.</summary>
internal sealed record PageClipMeasure(
    string ClipId,
    bool Found,
    string Tag,
    bool Visible,
    double[] Box,
    double[] Matrix,
    double[] Content,
    string ObjectFit,
    string ObjectPosition,
    double Opacity,
    double NaturalWidth,
    double NaturalHeight,
    string[] Unsupported);

internal sealed record PageMeasureResult(IReadOnlyList<PageClipMeasure> Clips, IReadOnlyList<string> Warnings);

/// <summary>
/// A picture that goes behind the clips of one render: unmultiplied RGBA in sRGB, row by row from the top, in the shared memory that the host
/// filled. It is served to the page for as long as the render lasts, and read where it lies.
/// </summary>
internal sealed class PageBackdrop(nint pointer, int width, int height)
{
    public nint Pointer { get; } = pointer;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public int Length { get; } = checked(width * height * 4);
}

/// <summary>One rendered frame: the pixels were written to the buffer the caller handed in.</summary>
/// <param name="Stamp">
/// What names the frame in a later request that asks whether the page is as it was when it drew it; 0 when the page cannot tell at this time.
/// </param>
/// <param name="Unchanged">
/// The page is as it was when it drew the frame that the request named, so nothing was drawn and the target holds nothing of this request.
/// </param>
internal sealed record PageFrameResult(
    int PixelWidth,
    int PixelHeight,
    double SeekMilliseconds,
    double PaintMilliseconds,
    IReadOnlyList<string> Warnings,
    SharedTextureFrame? SharedTexture = null,
    long Stamp = 0,
    bool Unchanged = false);

/// <summary>
/// One page in an off-screen browser: it is opened once, then asked for its frame at a time.
/// </summary>
/// <remarks>
/// <para>
/// A frame is the page's own doing: <c>window.__hf.seek(t)</c> puts it at <c>t</c>, the worker waits for fonts, images
/// and pending seeks, then sends the browser the begin frame that paints it. The browser paints no frame of its own
/// accord, so nothing of the page moves between requests.
/// </para>
/// <para>Everything here runs on the CEF thread; <see cref="CefMainThread"/> is the scheduler.</para>
/// </remarks>
[ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs run without CEF.")]
internal sealed class PageSession : IPageEvents
{
    private const int PaintElementView = 0;

    // Seeks the page and waits for what the seek leaves pending. HyperFrames calls the same entry point without
    // waiting for a result; a page that returns a promise is waited for, and the runtime's own completion hook is too.
    private const string SeekScript = """
        (async function (t) {
          var failure = null;
          var hf = window.__hf;
          try {
            if (hf && typeof hf.seek === 'function') {
              var r = hf.seek(t);
              if (r && typeof r.then === 'function') await r;
            }
            if (typeof window.__hfWaitForSeekCompletion === 'function') await window.__hfWaitForSeekCompletion();
          } catch (e) { failure = String((e && e.stack) || e); }
          try { if (document.fonts && document.fonts.ready) await document.fonts.ready; } catch (e) { }
          var pending = [];
          var images = document.images || [];
          for (var i = 0; i < images.length; i++) {
            var img = images[i];
            if (!img.complete) {
              pending.push(new Promise(function (resolve) {
                img.addEventListener('load', resolve, { once: true });
                img.addEventListener('error', resolve, { once: true });
              }));
            } else if (img.decode) {
              pending.push(img.decode().catch(function () { }));
            }
          }
          var media = document.querySelectorAll('video,audio');
          for (var j = 0; j < media.length; j++) {
            var m = media[j];
            if (m.seeking) {
              pending.push(new Promise(function (resolve) { m.addEventListener('seeked', resolve, { once: true }); setTimeout(resolve, 2000); }));
            }
          }
          if (pending.length) await Promise.all(pending);
          // The length that the page has by now: a page reads its variables while it loads, so a seek after a load for new values is the
          // first moment that the length that comes from them can be read. The page's own object is read again, as a page can replace it.
          var duration = null;
          var hasSeek = false;
          try {
            var latest = window.__hf;
            hasSeek = !!(latest && typeof latest.seek === 'function');
            if (latest && typeof latest.duration === 'number' && isFinite(latest.duration)) duration = latest.duration;
          } catch (e) { }
          return { failure: failure, duration: duration, hasSeek: hasSeek };
        })(
        """;

    // Two animation frames of the worker's own: the page's are the ones its scripts ask for, which the watch of the document counts.
    private const string BarrierScript = "(function () { var b = window.__beutl; if (b) return b.barrier(); return new Promise(function (resolve) { var w = window.__beutlChangeWatch; var raf = w ? w.frame : function (f) { return requestAnimationFrame(f); }; raf(function () { raf(function () { resolve(true); }); }); }); })()";

    // Pre-installed helpers for seeking, clip isolation, style inspection and frame barriers: compiled once per document so a frame
    // does not re-send and re-parse thousands of bytes of JavaScript, and collapses seek + isolation + change probe into one CDP call.
    private const string PageHelpersScript = """
        (function () {
          var name = '__beutl';
          if (Object.prototype.hasOwnProperty.call(window, name)) return;
          var findClips = function () {
            var root = document.querySelector('[data-composition-id]') || document.body;
            var found = [];
            if (!root) return found;
            var seen = {};
            var all = root.querySelectorAll('[data-start]');
            for (var i = 0; i < all.length; i++) {
              var el = all[i];
              var id = el.getAttribute('id');
              if (el === root || !id || seen[id] === true) continue;
              var nested = false;
              for (var p = el.parentElement; p && p !== root; p = p.parentElement) {
                if (p.hasAttribute('data-start') || p.hasAttribute('data-composition-id')) { nested = true; break; }
              }
              if (nested) continue;
              seen[id] = true;
              found.push({ id: id, element: el });
            }
            return found;
          };
          var seek = async function (t) {
            var failure = null;
            var hf = window.__hf;
            try {
              if (hf && typeof hf.seek === 'function') {
                var r = hf.seek(t);
                if (r && typeof r.then === 'function') await r;
              }
              if (typeof window.__hfWaitForSeekCompletion === 'function') await window.__hfWaitForSeekCompletion();
            } catch (e) { failure = String((e && e.stack) || e); }
            try { if (document.fonts && document.fonts.ready) await document.fonts.ready; } catch (e) { }
            var pending = [];
            var images = document.images || [];
            for (var i = 0; i < images.length; i++) {
              var img = images[i];
              if (!img.complete) {
                pending.push(new Promise(function (resolve) {
                  img.addEventListener('load', resolve, { once: true });
                  img.addEventListener('error', resolve, { once: true });
                }));
              } else if (img.decode) {
                pending.push(img.decode().catch(function () { }));
              }
            }
            var media = document.querySelectorAll('video,audio');
            for (var j = 0; j < media.length; j++) {
              var m = media[j];
              if (m.seeking) {
                pending.push(new Promise(function (resolve) { m.addEventListener('seeked', resolve, { once: true }); setTimeout(resolve, 2000); }));
              }
            }
            if (pending.length) await Promise.all(pending);
            var duration = null;
            var hasSeek = false;
            try {
              var latest = window.__hf;
              hasSeek = !!(latest && typeof latest.seek === 'function');
              if (latest && typeof latest.duration === 'number' && isFinite(latest.duration)) duration = latest.duration;
            } catch (e) { }
            return { failure: failure, duration: duration, hasSeek: hasSeek };
          };
          var quote = function (s) { return '[id="' + s.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"]'; };
          var isolate = function (spec) {
            var w = window.__beutlChangeWatch;
            if (w) w.begin();
            try {
              var id = 'hf-clip-isolation';
              var old = document.getElementById(id);
              if (old) old.remove();
              if (spec === null) return false;
              var clips = findClips();
              var named = {};
              for (var n = 0; n < spec.clips.length; n++) named[spec.clips[n]] = true;
              var css;
              if (spec.page) {
                var hidden = clips.filter(function (c) { return named[c.id] !== true; });
                if (hidden.length === 0) return false;
                css = hidden.map(function (c) { return quote(c.id) + ', ' + quote(c.id) + ' *'; }).join(', ') + ' { visibility: hidden !important; }';
              } else {
                var shown = clips.filter(function (c) { return named[c.id] === true; });
                var except = shown.map(function (c) { var q = quote(c.id); return ':not(' + q + '):not(' + q + ' *)'; }).join('');
                css = 'html, html *' + except + ' { visibility: hidden !important; } html, body { background: transparent !important; }';
                for (var k = 0; k < shown.length; k++) {
                  css += ' ' + quote(shown[k].id) + ' { visibility: ' + getComputedStyle(shown[k].element).visibility + ' !important; }';
                }
              }
              var style = document.createElement('style');
              style.id = id;
              style.textContent = css;
              (document.head || document.documentElement).appendChild(style);
              return true;
            } finally {
              if (w) w.end();
            }
          };
          var styles = function (ids) {
            var none = function (v) { return v === undefined || v === null || v === '' || v === 'none'; };
            var scrollX = window.scrollX || 0;
            var scrollY = window.scrollY || 0;
            var radius = function (value, width, height) {
              var parts = String(value || '0').split(/\s+/);
              var one = function (text, basis) {
                var n = parseFloat(text);
                if (!isFinite(n)) return 0;
                return /%$/.test(text) ? n * basis / 100 : n;
              };
              return [one(parts[0], width), one(parts.length > 1 ? parts[1] : parts[0], height)];
            };
            var one = function (text) { return Math.abs(parseFloat(text) - 1) < 1e-6; };
            var turned = function (cs) {
              if (!none(cs.rotate) || !none(cs.perspective) || cs.transformStyle === 'preserve-3d') return true;
              if (!none(cs.scale) && !String(cs.scale).split(/\s+/).every(one)) return true;
              if (cs.zoom !== undefined && !one(cs.zoom)) return true;
              if (none(cs.transform)) return false;
              var m = /^matrix\(([^)]*)\)$/.exec(cs.transform);
              if (!m) return true;
              var v = m[1].split(',').map(parseFloat);
              return Math.abs(v[1]) > 1e-6 || Math.abs(v[2]) > 1e-6 || !one(v[0]) || !one(v[3]);
            };
            var out = [];
            for (var i = 0; i < ids.length; i++) {
              var el = document.getElementById(ids[i]);
              if (!el) continue;
              var cs = getComputedStyle(el);
              var r = el.getBoundingClientRect();
              var backdrop = cs.backdropFilter;
              if (none(backdrop)) backdrop = cs.webkitBackdropFilter;
              var radii = [];
              var corners = [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomRightRadius, cs.borderBottomLeftRadius];
              for (var c = 0; c < corners.length; c++) {
                var pair = radius(corners[c], r.width, r.height);
                radii.push(pair[0], pair[1]);
              }
              var opacity = 1;
              var shaped = false;
              for (var up = el; up && up.nodeType === 1; up = up.parentElement) {
                var ucs = up === el ? cs : getComputedStyle(up);
                var o = parseFloat(ucs.opacity);
                if (isFinite(o)) opacity *= o;
                if (turned(ucs)) shaped = true;
                if (up === el && (!none(ucs.clipPath) || !none(ucs.maskImage) || !none(ucs.webkitMaskImage))) shaped = true;
              }
              var will = cs.willChange || '';
              var root = parseFloat(cs.opacity) < 1 || !none(cs.filter) || !none(cs.maskImage) || !none(cs.webkitMaskImage) || !none(cs.clipPath)
                || !none(backdrop) || cs.mixBlendMode !== 'normal' || /opacity|filter|mask|clip-path|backdrop-filter|mix-blend-mode/.test(will);
              var blend = false;
              var deep = false;
              var all = el.getElementsByTagName('*');
              for (var k = 0; k < all.length && !(blend && deep); k++) {
                var d = getComputedStyle(all[k]);
                if (d.mixBlendMode !== 'normal') blend = true;
                if (!none(d.backdropFilter) || !none(d.webkitBackdropFilter)) deep = true;
              }
              out.push({
                id: ids[i], blend: cs.mixBlendMode || 'normal', backdrop: none(backdrop) ? '' : String(backdrop), opacity: opacity,
                box: [r.left + scrollX, r.top + scrollY, r.width, r.height], radii: radii, backdropRoot: root, shaped: shaped,
                descendantBlend: blend, descendantBackdrop: deep
              });
            }
            return out;
          };
          var api = {
            seek: seek,
            isolate: isolate,
            prepareFrame: async function (t, doSeek, applyIsolation, spec, doProbe, expectedDoc, expectedEpoch, expectedTimeoutTicks) {
              var w = window.__beutlChangeWatch;
              var reused = false;
              var preProbe = null;
              if (!doSeek && w && typeof expectedDoc === 'string' && typeof expectedEpoch === 'number' && typeof expectedTimeoutTicks === 'number') {
                preProbe = w.probe();
                if (preProbe && preProbe.stable && preProbe.doc === expectedDoc && preProbe.epoch === expectedEpoch && w.timeoutTicks() === expectedTimeoutTicks) {
                  reused = true;
                } else {
                  doSeek = true;
                  preProbe = null;
                }
              } else if (!doSeek) {
                doSeek = true;
              }
              var s = doSeek ? await seek(t) : null;
              var isolated = applyIsolation ? isolate(spec) : null;
              var probe = doProbe && w ? (reused ? preProbe : w.probe()) : null;
              return { failure: s ? s.failure : null, duration: s ? s.duration : null, hasSeek: s ? s.hasSeek : false, sought: doSeek, isolated: isolated, probe: probe };
            },
            prepareQuery: async function (t, clearIsolation, includeStyles, doProbe) {
              var s = await seek(t);
              if (clearIsolation) isolate(null);
              var ids = findClips().map(function (c) { return c.id; });
              var st = includeStyles && ids.length ? styles(ids) : null;
              var w = window.__beutlChangeWatch;
              var probe = doProbe && w ? w.probe() : null;
              var timeoutTicks = doProbe && w ? w.timeoutTicks() : -1;
              return { failure: s.failure, duration: s.duration, hasSeek: s.hasSeek, ids: ids, styles: st, probe: probe, timeoutTicks: timeoutTicks };
            },
            barrier: function () {
              return new Promise(function (resolve) {
                var w = window.__beutlChangeWatch;
                var raf = w ? w.frame : function (f) { return requestAnimationFrame(f); };
                raf(function () { raf(function () { resolve(true); }); });
              });
            }
          };
          Object.defineProperty(window, name, { value: api, writable: false, configurable: false, enumerable: false });
        })();
        """;

    private const string ReadyScript = """
        (function () {
          if (typeof window.__hfStartupError === 'string') return { error: window.__hfStartupError };
          var hf = window.__hf;
          return { ready: !!(hf && typeof hf.seek === 'function' && hf.duration > 0), hasSeek: !!(hf && typeof hf.seek === 'function'),
                   duration: hf && typeof hf.duration === 'number' ? hf.duration : null,
                   complete: document.readyState === 'complete', url: location.href };
        })()
        """;

    private const string DeclarationsScript = """
        (function () {
          var found = [];
          // The document element matches the selector as well, and comes first.
          var nodes = [].slice.call(document.querySelectorAll('[data-composition-variables]'));
          for (var i = 0; i < nodes.length; i++) {
            var raw = nodes[i].getAttribute('data-composition-variables');
            if (raw) found.push(raw);
          }
          return found;
        })()
        """;

    // The top-level timed clips of a composition: the elements that have an id and a data-start and that no other timed element or
    // composition holds, in the root (the outermost data-composition-id, or the body); the editor's reader of compositions says the same.
    // Each is its id and its element, in the order of the document.
    private const string FindClipsFunction = """
        var findClips = function () {
          var root = document.querySelector('[data-composition-id]') || document.body;
          var found = [];
          if (!root) return found;
          var seen = {};
          var all = root.querySelectorAll('[data-start]');
          for (var i = 0; i < all.length; i++) {
            var el = all[i];
            var name = el.getAttribute('id');
            if (el === root || !name || seen[name] === true) continue;
            var nested = false;
            for (var p = el.parentElement; p && p !== root; p = p.parentElement) {
              if (p.hasAttribute('data-start') || p.hasAttribute('data-composition-id')) { nested = true; break; }
            }
            if (nested) continue;
            seen[name] = true;
            found.push({ id: name, element: el });
          }
          return found;
        };
        """;

    // Draws some of the top-level timed clips of a composition, and the page itself or not, and hides the rest. Given
    // { page, clips: [ids] }: with the page, only the clips that are not named are hidden, which leaves the page and the named clips as
    // they compose; without it, everything that is not a named clip or inside one is hidden, the root and the body with their
    // backgrounds included, and each clip keeps the visibility that the page gave it, so a page that hides a clip outside its window
    // still does. A clip that the page does not have is not drawn. Given null, the style is taken away. A style sheet does it, and
    // not the elements' own style, so what a page sets while it seeks is left as it is.
    private const string IsolationStyleHead = """
        (function (spec) {
          var id = 'hf-clip-isolation';
          var old = document.getElementById(id);
          if (old) old.remove();
          if (spec === null) return 0;
        """;

    private const string IsolationStyleBody = """
          var clips = findClips();
          var quote = function (name) { return '[id="' + name.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"]'; };
          var named = {};
          for (var n = 0; n < spec.clips.length; n++) named[spec.clips[n]] = true;
          var css;
          if (spec.page) {
            var hidden = clips.filter(function (c) { return named[c.id] !== true; });
            if (hidden.length === 0) return clips.length;
            css = hidden.map(function (c) { return quote(c.id) + ', ' + quote(c.id) + ' *'; }).join(', ') + ' { visibility: hidden !important; }';
          } else {
            var shown = clips.filter(function (c) { return named[c.id] === true; });
            var except = shown.map(function (c) { var q = quote(c.id); return ':not(' + q + '):not(' + q + ' *)'; }).join('');
            css = 'html, html *' + except + ' { visibility: hidden !important; } html, body { background: transparent !important; }';
            // What the page made of each clip before the style, which is read with the style gone.
            for (var k = 0; k < shown.length; k++) {
              css += ' ' + quote(shown[k].id) + ' { visibility: ' + getComputedStyle(shown[k].element).visibility + ' !important; }';
            }
          }
          var style = document.createElement('style');
          style.id = id;
          style.textContent = css;
          (document.head || document.documentElement).appendChild(style);
          return clips.length;
        })(
        """;

    private const string IsolationStyleScript = IsolationStyleHead + "\n" + FindClipsFunction + "\n" + IsolationStyleBody;

    // Puts a picture at the bottom of the composition, as what is behind its clips, for a render that reads what Beutl drew under it: a canvas
    // that is the first child of the composition's root, fixed to the viewport, and the lowest of the stacking context it is in, so that the
    // clips' blend modes and backdrop filters see it as they see anything painted before them. It is drawn from the picture the host
    // handed over, which is served under a name of the page's origin. A style of the isolation hides what is not a clip, and the canvas
    // keeps its own visibility with an !important of its own, which a style sheet's does not override. It is taken away when the frame is drawn.
    private const string InstallBackdropScript = """
        (async function (pixelWidth, pixelHeight, cssWidth, cssHeight, url) {
          var old = document.getElementById('hf-backdrop');
          if (old) old.remove();
          var response = await fetch(url, { cache: 'no-store' });
          if (!response.ok) throw new Error('The picture behind the clips was not served: ' + response.status);
          var bytes = new Uint8ClampedArray(await response.arrayBuffer());
          if (bytes.length !== pixelWidth * pixelHeight * 4) throw new Error('The picture behind the clips has ' + bytes.length + ' bytes.');
          var canvas = document.createElement('canvas');
          canvas.id = 'hf-backdrop';
          canvas.width = pixelWidth;
          canvas.height = pixelHeight;
          var set = function (name, value) { canvas.style.setProperty(name, value, 'important'); };
          set('position', 'fixed'); set('left', '0'); set('top', '0'); set('right', 'auto'); set('bottom', 'auto');
          set('width', cssWidth + 'px'); set('height', cssHeight + 'px');
          set('margin', '0'); set('padding', '0'); set('border', '0'); set('display', 'block');
          set('max-width', 'none'); set('max-height', 'none'); set('z-index', '-2147483648'); set('pointer-events', 'none');
          set('visibility', 'visible'); set('opacity', '1'); set('transform', 'none'); set('filter', 'none'); set('mix-blend-mode', 'normal');
          canvas.getContext('2d').putImageData(new ImageData(bytes, pixelWidth, pixelHeight), 0, 0);
          var root = document.querySelector('[data-composition-id]') || document.body;
          root.insertBefore(canvas, root.firstChild);
          return true;
        })(
        """;

    private const string RemoveBackdropScript = """
        (function () {
          var old = document.getElementById('hf-backdrop');
          if (old) old.remove();
          return true;
        })()
        """;

    // The ids of the top-level timed clips, in the order of the document.
    private const string ClipIdsHead = """
        (function () {
        """;

    private const string ClipIdsBody = """
          return findClips().map(function (c) { return c.id; });
        })()
        """;

    private const string ClipIdsScript = ClipIdsHead + "\n" + FindClipsFunction + "\n" + ClipIdsBody;

    // What the style of each given clip does to what is behind it, as the page is after its seek: the clip's own mix-blend-mode and
    // backdrop-filter, its opacity (with that of what it is inside), its border box and corner radii, whether it is a backdrop root,
    // whether its box is not the rectangle the browser reports (a turn, a skew, 3D, a clip path or a mask, on it or on what it is inside),
    // and whether anything in it has a mix-blend-mode or a backdrop-filter. Nothing is drawn, and nothing is left changed.
    private const string ClipStylesScript = """
        (function (ids) {
          var none = function (v) { return v === undefined || v === null || v === '' || v === 'none'; };
          var scrollX = window.scrollX || 0;
          var scrollY = window.scrollY || 0;
          var radius = function (value, width, height) {
            var parts = String(value || '0').split(/\s+/);
            var one = function (text, basis) {
              var n = parseFloat(text);
              if (!isFinite(n)) return 0;
              return /%$/.test(text) ? n * basis / 100 : n;
            };
            return [one(parts[0], width), one(parts.length > 1 ? parts[1] : parts[0], height)];
          };
          // Only a translation leaves the box, the radii of its corners and a blur in the pixels of the page. A rotation, a skew, 3D and a
          // scale (of the transform, of the property of that name, and a zoom) leave the box scaled or turned and the rest as it was written.
          var one = function (text) { return Math.abs(parseFloat(text) - 1) < 1e-6; };
          var turned = function (cs) {
            if (!none(cs.rotate) || !none(cs.perspective) || cs.transformStyle === 'preserve-3d') return true;
            if (!none(cs.scale) && !String(cs.scale).split(/\s+/).every(one)) return true;
            if (cs.zoom !== undefined && !one(cs.zoom)) return true;
            if (none(cs.transform)) return false;
            var m = /^matrix\(([^)]*)\)$/.exec(cs.transform);
            if (!m) return true;
            var v = m[1].split(',').map(parseFloat);
            return Math.abs(v[1]) > 1e-6 || Math.abs(v[2]) > 1e-6 || !one(v[0]) || !one(v[3]);
          };
          var out = [];
          for (var i = 0; i < ids.length; i++) {
            var el = document.getElementById(ids[i]);
            if (!el) continue;
            var cs = getComputedStyle(el);
            var r = el.getBoundingClientRect();
            var backdrop = cs.backdropFilter;
            if (none(backdrop)) backdrop = cs.webkitBackdropFilter;
            var radii = [];
            var corners = [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomRightRadius, cs.borderBottomLeftRadius];
            for (var c = 0; c < corners.length; c++) {
              var pair = radius(corners[c], r.width, r.height);
              radii.push(pair[0], pair[1]);
            }
            var opacity = 1;
            var shaped = false;
            for (var up = el; up && up.nodeType === 1; up = up.parentElement) {
              var ucs = up === el ? cs : getComputedStyle(up);
              var o = parseFloat(ucs.opacity);
              if (isFinite(o)) opacity *= o;
              if (turned(ucs)) shaped = true;
              if (up === el && (!none(ucs.clipPath) || !none(ucs.maskImage) || !none(ucs.webkitMaskImage))) shaped = true;
            }
            var will = cs.willChange || '';
            var root = parseFloat(cs.opacity) < 1 || !none(cs.filter) || !none(cs.maskImage) || !none(cs.webkitMaskImage) || !none(cs.clipPath)
              || !none(backdrop) || cs.mixBlendMode !== 'normal' || /opacity|filter|mask|clip-path|backdrop-filter|mix-blend-mode/.test(will);
            var blend = false;
            var deep = false;
            var all = el.getElementsByTagName('*');
            for (var k = 0; k < all.length && !(blend && deep); k++) {
              var d = getComputedStyle(all[k]);
              if (d.mixBlendMode !== 'normal') blend = true;
              if (!none(d.backdropFilter) || !none(d.webkitBackdropFilter)) deep = true;
            }
            out.push({
              id: ids[i], blend: cs.mixBlendMode || 'normal', backdrop: none(backdrop) ? '' : String(backdrop), opacity: opacity,
              box: [r.left + scrollX, r.top + scrollY, r.width, r.height], radii: radii, backdropRoot: root, shaped: shaped,
              descendantBlend: blend, descendantBackdrop: deep
            });
          }
          return out;
        })(
        """;

    // Where the browser lays out some elements of the page, as the page is after its seek: each element's border box and content
    // box, its own transform about its origin, the opacity of it and of what it is inside, and what it or what it is inside does
    // that a position, a size, an opacity and a 2D transform cannot say. Nothing is drawn, and nothing is left changed: the one
    // thing set, the transform of an element to read its box without it, is put back.
    private const string MeasureScript = """
        (function (ids) {
          var scrollX = window.scrollX || 0;
          var scrollY = window.scrollY || 0;
          var num = function (v) { var n = parseFloat(v); return isFinite(n) ? n : 0; };
          var none = function (v) { return v === undefined || v === '' || v === 'none' || v === 'normal'; };
          var transparent = function (v) { return /^(transparent|rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\))$/.test(v); };
          var set = function (cs, bad, prefix) {
            if (!none(cs.filter)) bad.push(prefix + 'filter');
            if (!none(cs.backdropFilter) && !none(cs.webkitBackdropFilter)) bad.push(prefix + 'backdrop-filter');
            if (!none(cs.clipPath)) bad.push(prefix + 'clip-path');
            if (!none(cs.maskImage) || !none(cs.webkitMaskImage)) bad.push(prefix + 'mask');
            if (cs.mixBlendMode !== 'normal') bad.push(prefix + 'mix-blend-mode');
            if (!none(cs.translate) || !none(cs.rotate) || !none(cs.scale) || !none(cs.perspective)) bad.push(prefix + 'translate, rotate, scale or perspective');
            if (cs.transformStyle === 'preserve-3d') bad.push(prefix + 'transform-style');
          };
          var measure = function (id) {
            var r = { clipId: id, found: false, tag: '', visible: false, box: [], matrix: [1, 0, 0, 1, 0, 0], content: [], objectFit: '',
                      objectPosition: '', opacity: 1, naturalWidth: 0, naturalHeight: 0, unsupported: [] };
            var el = document.getElementById(id);
            if (!el) return r;
            r.found = true;
            r.tag = el.tagName.toLowerCase();
            var cs = getComputedStyle(el);
            var bad = [];
            set(cs, bad, '');
            if (cs.boxShadow !== 'none') bad.push('box-shadow');
            if (cs.outlineStyle !== 'none' && num(cs.outlineWidth) > 0) bad.push('outline');
            if (['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].some(function (c) { return num(cs['border' + c + 'Radius']) > 0; })) bad.push('border-radius');
            if (['Top', 'Right', 'Bottom', 'Left'].some(function (s) { return cs['border' + s + 'Style'] !== 'none' && num(cs['border' + s + 'Width']) > 0; })) bad.push('border');
            if (cs.backgroundImage !== 'none' || !transparent(cs.backgroundColor)) bad.push('background');
            var own = cs.transform === 'none' ? new DOMMatrix() : new DOMMatrix(cs.transform);
            if (!own.is2D) bad.push('3D transform');
            var shown = cs.display !== 'none' && cs.visibility === 'visible';
            var opacity = num(cs.opacity);

            // The box where the layout puts it, which is read with the element's own transform taken away.
            var inline = el.style.getPropertyValue('transform');
            var priority = el.style.getPropertyPriority('transform');
            el.style.setProperty('transform', 'none', 'important');
            var rect = el.getBoundingClientRect();
            el.style.removeProperty('transform');
            if (inline) el.style.setProperty('transform', inline, priority);
            var left = rect.left + scrollX, top = rect.top + scrollY;

            for (var a = el.parentElement; a; a = a.parentElement) {
              var ac = getComputedStyle(a);
              if (ac.display === 'none') shown = false;
              opacity *= num(ac.opacity);
              set(ac, bad, 'what it is inside: ');
              if (ac.transform !== 'none') bad.push('what it is inside: transform');
              if (ac.overflowX !== 'visible' || ac.overflowY !== 'visible') {
                // What clips its content with rounded corners cuts an image in a way that a position and a size cannot say.
                if (['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].some(function (c) { return num(ac['border' + c + 'Radius']) > 0; })) {
                  bad.push('what it is inside: a rounded clip (overflow with border-radius)');
                }
                var ar = a.getBoundingClientRect();
                var inner = [ar.left + a.clientLeft, ar.top + a.clientTop, a.clientWidth, a.clientHeight];
                if (a === document.documentElement || a === document.body) inner = [0, 0, window.innerWidth, window.innerHeight];
                var eps = 0.5;
                if (rect.left < inner[0] - eps || rect.top < inner[1] - eps || rect.right > inner[0] + inner[2] + eps || rect.bottom > inner[1] + inner[3] + eps) {
                  bad.push('what it is inside cuts it');
                }
              }
            }
            if (left < -0.5 || top < -0.5 || left + rect.width > window.innerWidth + 0.5 || top + rect.height > window.innerHeight + 0.5) bad.push('it is partly outside the page');

            var origin = cs.transformOrigin.split(/\s+/);
            var ox = num(origin[0]), oy = num(origin[1]);
            var total = new DOMMatrix().translate(ox, oy).multiply(own).translate(-ox, -oy);
            var b = new DOMMatrix().translate(left, top).multiply(total);
            var bl = num(cs.borderLeftWidth), bt = num(cs.borderTopWidth), br = num(cs.borderRightWidth), bb = num(cs.borderBottomWidth);
            var pl = num(cs.paddingLeft), pt = num(cs.paddingTop), pr = num(cs.paddingRight), pb = num(cs.paddingBottom);
            r.box = [left, top, rect.width, rect.height];
            r.matrix = [b.a, b.b, b.c, b.d, b.e, b.f];
            r.content = [bl + pl, bt + pt, rect.width - bl - br - pl - pr, rect.height - bt - bb - pt - pb];
            r.objectFit = cs.objectFit;
            r.objectPosition = cs.objectPosition;
            r.opacity = opacity;
            r.visible = shown && opacity > 0 && rect.width > 0 && rect.height > 0;
            r.naturalWidth = el.naturalWidth || el.videoWidth || 0;
            r.naturalHeight = el.naturalHeight || el.videoHeight || 0;
            r.unsupported = bad.filter(function (item, index) { return bad.indexOf(item) === index; });
            return r;
          };
          return ids.map(measure);
        })(
        """;

    // Takes away the peer connection from every document, before its own scripts run: its sockets go to the servers that its
    // own configuration names, past the request filter and the name rule, and nothing that is drawn needs one. It is a script
    // of its own, installed once, that does not depend on anything a page or a caller supplies.
    private const string IsolationScript = """
        (function () {
          ['RTCPeerConnection', 'webkitRTCPeerConnection'].forEach(function (name) {
            try { delete window[name]; } catch (e) { }
          });
        })();
        """;

    // Applies the variables to the elements that bind to them in the markup, as HyperFrames' runtime does: data-var-text sets an
    // element's own text, data-var-src the src of an image, a video or a sound, and each string, number and boolean is a custom property
    // of the root element. A composition inherits it, and with it what the page does to it there, so only one whose own style sets the
    // property, as HyperFrames' editor writes the defaults, is given the value as well. The page's scripts find what is above them bound,
    // since they read it (to split a title into letters, or to measure it), so the values are written while the parser reads and not only
    // when it is done. The document is watched only until it has been read, and a value is written once, so what the page does with it
    // afterwards stays.
    private const string VariableBindingScript = """
        (function () {
          var texts = new WeakSet();
          var sources = new WeakSet();
          var properties = new WeakMap();
          var isScalar = function (value) { return typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean'; };
          // Whether the parser has left the element, so that no more of its own text is to come: the document has been read, or
          // something follows the element or one that holds it.
          var isParsed = function (element) {
            if (document.readyState !== 'loading') return true;
            for (var node = element; node; node = node.parentNode) if (node.nextSibling) return true;
            return false;
          };
          // The element's own text: what its element children hold is theirs.
          var setText = function (element, text) {
            if (element.childElementCount === 0) { element.textContent = text; return; }
            var written = false;
            element.childNodes.forEach(function (node) {
              if (node.nodeType !== 3) return;
              node.nodeValue = written ? '' : text;
              written = true;
            });
            if (!written) element.insertBefore(document.createTextNode(text), element.firstChild);
          };
          var apply = function () {
            var values;
            try { values = window.__hyperframes.getVariables(); } catch (e) { return; }
            var ids = Object.keys(values || {});
            if (ids.length === 0) return;
            [document.documentElement].concat(Array.from(document.querySelectorAll('[data-composition-id]'))).forEach(function (root) {
              var given = properties.get(root);
              if (!given) properties.set(root, given = new Set());
              ids.forEach(function (id) {
                if (given.has(id) || !isScalar(values[id])) return;
                given.add(id);
                if (root !== document.documentElement && root.style.getPropertyValue('--' + id) === '') return;
                root.style.setProperty('--' + id, String(values[id]).replace(/[;{}<>\r\n]/g, ''));
              });
            });
            document.querySelectorAll('img[data-var-src],video[data-var-src],audio[data-var-src],source[data-var-src]').forEach(function (element) {
              var value = values[element.getAttribute('data-var-src').trim()];
              if (sources.has(element) || typeof value !== 'string' || value === '') return;
              sources.add(element);
              if (element.getAttribute('src') !== value) element.setAttribute('src', value);
            });
            document.querySelectorAll('[data-var-text]').forEach(function (element) {
              var value = values[element.getAttribute('data-var-text').trim()];
              if (texts.has(element) || !isScalar(value) || !isParsed(element)) return;
              texts.add(element);
              setText(element, String(value));
            });
          };
          var observer = new MutationObserver(apply);
          observer.observe(document, { childList: true, subtree: true });
          // Before the deferred and module scripts run, which read the elements too.
          document.addEventListener('readystatechange', function () { if (document.readyState === 'interactive') apply(); });
          // For what scripts have made by then: heard on the window, which comes after the listeners of the document.
          window.addEventListener('DOMContentLoaded', function () { apply(); observer.disconnect(); });
        })();
        """;

    // Tells whether the page is as it was at the last time it was asked, without drawing it. A frame of a page is the page's state, which a
    // seek sets, and the browser paints what that state is: so the state is what is watched, and a frame that was drawn for a state stands for
    // every time the state is the same. It is a count that goes up whenever anything that can change a pixel is seen to have changed since the
    // question before: a write that the page's own scripts made to the document (what a MutationObserver sees, leaving out a write that
    // put back what was there), a style sheet that is not what it was or is turned off or has other media, an animation that is not where it
    // was or has other keyframes or another target, a scroll that a script made, a form control that holds another value. Whatever moves
    // without a write, or that is not seen, makes the page one that cannot be told: a canvas, a video, a frame, a picture that can move
    // (a GIF, APNG, WebP or AVIF, named in a source, a srcset, a picture, an SVG image or a CSS url), an animation that runs on its own,
    // a callback of an animation frame that is pending, a font or a picture that is still loading, a shadow tree, a style sheet too big to
    // read each time. The answer is then not stable, and the frame is drawn every time, as it was before.
    // The worker's own writes (the isolation style, the picture behind the clips) are left out by bracketing them in begin and end.
    private const string ChangeWatchScript = """
        (function () {
          var name = '__beutlChangeWatch';
          if (Object.prototype.hasOwnProperty.call(window, name)) return;
          var epoch = 1;
          var nonce = String(performance.timeOrigin);
          var queue = [];
          var touched = false;
          var opaque = '';
          var previous = null;
          var shadowsLooked = false;
          var dynamicClean = false;
          var observer = null;
          var absorb = function (list) {
            for (var i = 0; i < list.length; i++) queue.push(list[i]);
            // Nobody asked for a long while, and the page wrote a great deal: that it did is all there is to remember.
            if (queue.length > 20000) { queue.length = 0; touched = true; }
          };
          try {
            observer = new MutationObserver(absorb);
            observer.observe(document, { subtree: true, childList: true, attributes: true, attributeOldValue: true, characterData: true, characterDataOldValue: true });
          } catch (e) { opaque = 'no observer'; }

          // A scroll position is not written to the document, so the scripts that set it say so.
          var touch = function () { touched = true; };
          var wrap = function (target, key) {
            var d = Object.getOwnPropertyDescriptor(target, key);
            if (!d) return;
            try {
              if (typeof d.value === 'function') {
                var original = d.value;
                Object.defineProperty(target, key, { value: function () { touch(); return original.apply(this, arguments); }, writable: true, configurable: true, enumerable: d.enumerable });
              } else if (d.set) {
                var setter = d.set;
                Object.defineProperty(target, key, { get: d.get, set: function (v) { touch(); return setter.call(this, v); }, configurable: true, enumerable: d.enumerable });
              }
            } catch (e) { opaque = 'no hook'; }
          };
          ['scrollTop', 'scrollLeft', 'scroll', 'scrollTo', 'scrollBy', 'scrollIntoView'].forEach(function (key) { wrap(Element.prototype, key); });
          ['scroll', 'scrollTo', 'scrollBy'].forEach(function (key) { wrap(window, key); });
          // A shadow tree has its own writes, which the observer of the document does not see.
          var attach = Element.prototype.attachShadow;
          if (typeof attach === 'function') {
            Element.prototype.attachShadow = function () { opaque = 'shadow tree'; return attach.apply(this, arguments); };
          }
          // What a page leaves for the next animation frame is done in the frame that the worker draws, and is not there when it is asked
          // whether the page changed: a seek that stores the time and a loop of frames that puts it in the document, or a seek that leaves its
          // writes to a frame. The question is asked before any frame of the new time, so a page that has a callback of a frame pending cannot
          // be told, whatever it will do with it. The worker's own frames are not the page's: they are asked for without being counted.
          var nativeFrame = window.requestAnimationFrame;
          var nativeCancel = window.cancelAnimationFrame;
          var pendingFrames = new Set();
          if (typeof nativeFrame === 'function') {
            window.requestAnimationFrame = function (callback) {
              var handle = nativeFrame.call(window, function (time) {
                pendingFrames.delete(handle);
                return callback(time);
              });
              pendingFrames.add(handle);
              return handle;
            };
          }
          if (typeof nativeCancel === 'function') {
            window.cancelAnimationFrame = function (handle) {
              pendingFrames.delete(handle);
              return nativeCancel.call(window, handle);
            };
          }
          // The next tick may fall between this probe and the paint even if no tick fell between probes.
          // Browser interval and timeout ids share a pool, so either clear function can cancel an interval.
          var intervals = new Set();
          var setIntervalNative = window.setInterval;
          window.setInterval = function () {
            var id = setIntervalNative.apply(this, arguments);
            intervals.add(id);
            return id;
          };
          var setTimeoutNative = window.setTimeout;
          var timeoutTicks = 0;
          window.setTimeout = function (cb) {
            if (typeof cb === 'function') {
              var args = Array.prototype.slice.call(arguments, 2);
              return setTimeoutNative.call(window, function () {
                timeoutTicks++;
                return cb.apply(this, args);
              }, arguments[1]);
            }
            if (typeof cb === 'string') {
              var code = cb;
              return setTimeoutNative.call(window, function () {
                timeoutTicks++;
                return (0, eval)(code);
              }, arguments[1]);
            }
            return setTimeoutNative.apply(this, arguments);
          };
          ['clearInterval', 'clearTimeout'].forEach(function (key) {
            var clear = window[key];
            window[key] = function (id) {
              var result = clear.apply(this, arguments);
              intervals.delete(id);
              return result;
            };
          });
          // A box that is observed is laid out again after a seek in a callback that runs in the frame, so a page that observes boxes cannot
          // be told either.
          ['ResizeObserver', 'IntersectionObserver'].forEach(function (key) {
            var Native = window[key];
            if (typeof Native !== 'function') return;
            var Watched = function () { opaque = key; return Reflect.construct(Native, arguments, new.target || Watched); };
            Watched.prototype = Native.prototype;
            window[key] = Watched;
          });

          // What the writes since the question before come to: a node that came or went counts, except where one text was taken out and an
          // equal one put in its place (what setting the text of an element to what it has does); and so does a value that is not the one it
          // was, where the value at the start of the writes is the old value of the first record of it. A write to what is not in the
          // document paints nothing; where it is put in, a record of the document says so.
          var replacedByTheSame = function (plan) {
            var gone = plan.removed.filter(function (n) { return plan.added.indexOf(n) < 0; });
            var came = plan.added.filter(function (n) { return plan.removed.indexOf(n) < 0; });
            if (gone.length !== 1 || came.length !== 1 || gone[0].nodeType !== 3 || came[0].nodeType !== 3) return false;
            var from = plan.removedAt[plan.removed.indexOf(gone[0])];
            var to = plan.addedAt[plan.added.indexOf(came[0])];
            return gone[0].data === came[0].data && from.before === to.before && from.after === to.after;
          };
          var written = function (records) {
            var first = new Map();
            var plans = new Map();
            for (var i = 0; i < records.length; i++) {
              var r = records[i];
              if (r.type === 'childList') {
                if (!r.target.isConnected) continue;
                var plan = plans.get(r.target);
                if (!plan) { plan = { removed: [], removedAt: [], added: [], addedAt: [] }; plans.set(r.target, plan); }
                var context = { before: r.previousSibling, after: r.nextSibling };
                for (var a = 0; a < r.removedNodes.length; a++) { plan.removed.push(r.removedNodes[a]); plan.removedAt.push(context); }
                for (var b = 0; b < r.addedNodes.length; b++) { plan.added.push(r.addedNodes[b]); plan.addedAt.push(context); }
                continue;
              }
              if (!r.target.isConnected) continue;
              var list = first.get(r.target);
              if (!list) { list = []; first.set(r.target, list); }
              var key = r.type === 'attributes' ? '@' + (r.attributeNamespace || '') + '|' + r.attributeName : '#';
              var known = false;
              for (var k = 0; k < list.length; k++) if (list[k].key === key) { known = true; break; }
              if (!known) list.push({ key: key, name: r.attributeName, ns: r.attributeNamespace, old: r.oldValue });
            }
            var changed = false;
            plans.forEach(function (plan) {
              if (!changed && !replacedByTheSame(plan)) changed = true;
            });
            if (changed) return true;
            first.forEach(function (list, target) {
              if (changed) return;
              for (var j = 0; j < list.length; j++) {
                var item = list[j];
                var now = item.key === '#' ? target.data : (item.ns ? target.getAttributeNS(item.ns, item.name) : target.getAttribute(item.name));
                if (now !== item.old) { changed = true; return; }
              }
            });
            return changed;
          };

          var dynamic = 'canvas,video,audio,iframe,frame,object,embed,marquee,animate,animateTransform,animateMotion,set,'
            + '[style*=".gif" i],[style*=".apng" i],[style*=".webp" i],[style*=".avif" i],'
            + '[style*="image/gif" i],[style*="image/apng" i],[style*="image/webp" i],[style*="image/avif" i]';
          // A picture that can move, by its name or by its type: nothing says that a file of these kinds does not, and a still one is not told
          // from an animated one without decoding it, so a page that has any of them cannot be told.
          var animatedPicture = /\.(gif|apng|webp|avif)\b|image\/(gif|apng|webp|avif)/i;
          var urlOf = function (url) {
            var text = String(url);
            return text.slice(0, 5) === 'data:' ? text.slice(0, 64) : text;
          };
          var cssAnimation = typeof CSSAnimation === 'function' ? CSSAnimation : null;
          var cssTransition = typeof CSSTransition === 'function' ? CSSTransition : null;
          var importRule = typeof CSSImportRule === 'function' ? CSSImportRule : null;
          // A number for each element an animation has, so that a target that moves is a change.
          var targets = new WeakMap();
          var targetCount = 0;
          var idOf = function (node) {
            if (!node) return 0;
            var id = targets.get(node);
            if (!id) { id = ++targetCount; targets.set(node, id); }
            return id;
          };

          var hash = function (h, text) {
            for (var i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619) >>> 0;
            return h;
          };

          // Why the page cannot be told, or an empty string; and what the state is that is read: where the animations are and what they do
          // there, what the style sheets say and whether they are on, what the form controls hold.
          var look = function () {
            if (opaque) return { why: opaque };
            if (!shadowsLooked) {
              shadowsLooked = true;
              var all = document.getElementsByTagName('*');
              for (var a = 0; a < all.length; a++) if (all[a].shadowRoot) { opaque = 'shadow tree'; return { why: opaque }; }
            }
            if (intervals.size > 0) return { why: 'the page has a running interval' };
            if (pendingFrames.size > 0) return { why: 'an animation frame of the page is pending' };
            if (document.fonts && document.fonts.status !== 'loaded') return { why: 'fonts' };
            var images = document.images;
            for (var i = 0; i < images.length; i++) {
              if (!images[i].complete) return { why: 'picture' };
              // What srcset and picture chose is the current source.
              if (animatedPicture.test(urlOf(images[i].currentSrc || images[i].src))) return { why: 'animated picture' };
            }
            if (!dynamicClean) {
              // The pictures of an SVG are not in document.images.
              var drawn = document.getElementsByTagName('image');
              for (var v = 0; v < drawn.length; v++) {
                if (animatedPicture.test(urlOf(drawn[v].getAttribute('href') || drawn[v].getAttribute('xlink:href') || ''))) return { why: 'animated picture' };
              }
              if (document.querySelector(dynamic)) return { why: 'dynamic element' };
              dynamicClean = true;
            }
            var h = 2166136261;
            var animations = document.getAnimations ? document.getAnimations() : [];
            var scripted = 0;
            for (var n = 0; n < animations.length; n++) {
              var animation = animations[n];
              if (animation.playState === 'running' || animation.playState === 'pending') return { why: 'animation' };
              var effect = animation.effect;
              var timing = null;
              try { timing = effect && effect.getComputedTiming ? effect.getComputedTiming() : null; } catch (e) { }
              h = hash(h, timing ? timing.phase + ':' + timing.progress + ':' + timing.currentIteration : 'time:' + animation.currentTime);
              if (effect) {
                // Where an animation is does not say what it does there: its target and its keyframes are state too, and a script can replace
                // either while the progress stays.
                h = hash(h, idOf(effect.target) + '|' + (effect.pseudoElement || '') + '|' + effect.composite + '|' + effect.iterationComposite);
                var ofStyle = (cssAnimation && animation instanceof cssAnimation) || (cssTransition && animation instanceof cssTransition);
                if (!ofStyle) {
                  // The keyframes of a style sheet are read with the sheet; those of a script are read here, and a page with many is not told.
                  if (++scripted > 64) return { why: 'animations' };
                  try { h = hash(h, JSON.stringify(effect.getKeyframes()) + JSON.stringify(effect.getTiming())); } catch (e) { return { why: 'animation' }; }
                }
              }
            }
            var sheets = [];
            for (var s = 0; s < document.styleSheets.length; s++) sheets.push(document.styleSheets[s]);
            var adopted = document.adoptedStyleSheets || [];
            for (var d = 0; d < adopted.length; d++) sheets.push(adopted[d]);
            var count = 0;
            var untold = '';
            var onOf = function (sheet) { return (sheet.disabled ? 'off' : 'on') + '|' + (sheet.media ? sheet.media.mediaText : ''); };
            var scan = function (rules, depth) {
              for (var u = 0; u < rules.length; u++) {
                var rule = rules[u];
                var text = rule.cssText;
                if (animatedPicture.test(text)) { untold = 'animated picture'; return; }
                h = hash(h, text);
                if (++count > 4000) { untold = 'style sheet'; return; }
                // A sheet that a rule imports is not one of the document's, and what it says is part of the page; one that is not there
                // yet, or cannot be, is not read.
                if (importRule && rule instanceof importRule) {
                  var inner = rule.styleSheet;
                  if (!inner || depth >= 4) { untold = 'style sheet'; return; }
                  h = hash(h, onOf(inner));
                  var innerRules = null;
                  try { innerRules = inner.cssRules; } catch (e) { continue; }
                  if (innerRules) { scan(innerRules, depth + 1); if (untold) return; }
                }
              }
            };
            for (var t = 0; t < sheets.length; t++) {
              // The style that hides the clips that are not drawn is the worker's, and says what is drawn, which the question is about
              // for each part of the page apart: it is not the state of the page.
              if (sheets[t].ownerNode && sheets[t].ownerNode.id === 'hf-clip-isolation') continue;
              // A sheet that a script turns off, or whose media it changes, has the same rules and the same nodes.
              h = hash(h, onOf(sheets[t]));
              var rules = null;
              try { rules = sheets[t].cssRules; } catch (e) { continue; }
              if (!rules) continue;
              scan(rules, 0);
              if (untold) return { why: untold };
            }
            h = hash(h, String(document.fonts ? document.fonts.size : 0));
            var controls = document.querySelectorAll('input,textarea,select');
            for (var c = 0; c < controls.length; c++) {
              var control = controls[c];
              h = hash(h, control.value + '|' + control.checked + '|' + control.selectedIndex);
            }
            return { why: '', state: h + ':' + count };
          };

          var api = {
            // The animation frame of the worker, which is not the page's: it is not told to the page.
            frame: function (callback) { return nativeFrame.call(window, callback); },
            // Count of page timeout callbacks that have executed, so query-seek reuse invalidates even if a timeout only mutates JS state.
            timeoutTicks: function () { return timeoutTicks; },
            // The writes of the page that are waiting are the page's, and are kept; what the worker writes next is not.
            begin: function () { if (observer) absorb(observer.takeRecords()); },
            end: function () { if (observer) observer.takeRecords(); },
            probe: function () {
              if (observer) absorb(observer.takeRecords());
              var records = queue;
              queue = [];
              if (records.length > 0 || touched || previous === null) dynamicClean = false;
              var seen = look();
              var cause = touched ? 'a script scrolled'
                : previous === null ? 'first question'
                : written(records) ? 'a write to the document'
                : seen.why !== '' ? 'cannot be told'
                : seen.state !== previous ? 'a style sheet, an animation, a control or the fonts'
                : '';
              touched = false;
              previous = seen.why === '' ? seen.state : null;
              if (cause !== '') epoch++;
              return { doc: nonce, epoch: epoch, stable: seen.why === '', why: seen.why, cause: cause };
            }
          };
          Object.defineProperty(window, name, { value: api, writable: false, configurable: false, enumerable: false });
        })();
        """;

    // Brackets the worker's own writes to the document, so that they are not taken for the page's.
    private const string WatchBegin = "(function () { var w = window.__beutlChangeWatch; if (w) w.begin(); try { return (";

    private const string WatchEnd = "); } finally { if (w) w.end(); } })()";

    private const string ProbeScript = "(function () { var w = window.__beutlChangeWatch; return w ? w.probe() : null; })()";


    private static readonly bool s_trace = Environment.GetEnvironmentVariable("BEUTL_CEF_TRACE") == "1";

    // BEUTL_HTML_REUSE=0 turns off what lets a frame that the page would draw again stand for the one before it: the page is then drawn
    // every time, as it was before.
    private static readonly bool s_watchChanges = Environment.GetEnvironmentVariable("BEUTL_HTML_REUSE") != "0";

    // The parts of a page that have a frame to compare with; more than this are the pages of an editor that asks for many different ones.
    private const int MaxPaintRecords = 32;

    // BEUTL_CEF_CHECK_REFS=1 makes a closing page wait until CEF has let go of its browser, and write whether it did. A reference that
    // a callback received and did not release keeps the browser for good, so this is how the tests tell that none was left.
    private static readonly bool s_checkReferences = Environment.GetEnvironmentVariable("BEUTL_CEF_CHECK_REFS") == "1";

    // How long the browser may take to finish one frame before it is taken for stuck and got going again, in milliseconds (see PaintAsync);
    // BEUTL_CEF_STUCK_MS=0 turns that off, which is how the tests tell what keeps a page from getting stuck from what gets it going.
    private static readonly int s_stuckAfterMilliseconds =
        int.TryParse(Environment.GetEnvironmentVariable("BEUTL_CEF_STUCK_MS"), out int stuckAfter) && stuckAfter >= 0 ? stuckAfter : 250;

    // BEUTL_CEF_TEST_DROP_REFRESHES=<n> makes the frames that answer the first n requests for the browser's frame of each render be
    // ignored, as CEF sends none when it drops a request; the tests use it to tell how the worker waits again.
    private static readonly int s_dropRefreshes =
        int.TryParse(Environment.GetEnvironmentVariable("BEUTL_CEF_TEST_DROP_REFRESHES"), out int drops) && drops > 0 ? drops : 0;

    // The interval before the extra begin frame on pages with animated images. Tests can extend it to close a page mid-frame.
    private static readonly long s_captureGapTicks =
        (int.TryParse(Environment.GetEnvironmentVariable("BEUTL_CEF_FRAME_GAP_MS"), out int gap) && gap >= 0 ? gap : 4) * Stopwatch.Frequency / 1000;

    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private readonly PageOptions _options;
    private readonly PageFiles _files;
    private readonly PageClient _client;
    private readonly DevToolsObserver _observer;
    private readonly Dictionary<int, TaskCompletionSource<JsonDocument>> _pending = [];
    private readonly PageWarnings _warnings = new();
    private unsafe cef_browser_t* _browser;
    private unsafe cef_browser_host_t* _host;
    private unsafe cef_registration_t* _registration;
    private int _messageId;
    private TaskCompletionSource? _created;
    private TaskCompletionSource? _closed;
    private TaskCompletionSource<bool>? _load;
    private TaskCompletionSource? _paint;
    private nint _target;
    private int _targetCapacity;
    private int _paintedWidth;
    private int _paintedHeight;
    // The frame the last paint left in a texture of the GPU instead of in the target; null when it is in the target.
    private SharedTextureFrame? _exported;
    private bool _requirePixels;
    // Set when making a texture failed once: the browser still draws on the GPU, and its frames are read into memory from then on.
    private bool _sharedTexturesFailed;
    private ISharedTextureExporter? _exporter;
    private string? _sharedTextureNote;
    private string? _loadedVariablesJson;
    private bool _isolationApplied;
    // The page state left by an immediately preceding QueryAsync, so a RenderAsync at the exact same time and variables
    // can skip a duplicate seek while replaying any warnings that seek reported.
    private QuerySeekState? _lastQuerySeek;
    // What the page was when each part of it was last drawn: the frame's stamp, and the state that the watch of the document gave then.
    private readonly Dictionary<string, PaintRecord> _paints = [];
    private long _nextStamp;
    private string? _bootstrapId;
    private string? _fault;
    private bool _closing;
    private bool _restartLogged;
    // Whether the page shows a picture that moves (see MovingPicture): a page that does not is spared what is done for one. A file is
    // served on another thread than the one that draws.
    private volatile bool _movingPicture;
    // The next seek waits for the extra begin frame requested by PrepareNextFrameAsync.
    private long _quietAt;
    // While positive, frames that come are ignored, as CEF sends none when it drops a request for the frame (see s_dropRefreshes).
    private int _testDropPaints;
    // How many frames CEF has drawn since the page was opened, whether somebody waited for them or not (a paint that
    // nobody waits for is dropped otherwise): the extra begin frame of PrepareNextFrameAsync is known to have drawn by it.
    private int _paintCount;
    private long _slowestBarrierMilliseconds;
    // Whether a barrier's frame has painted at all: a page whose frames carry damage paints from the barrier as a rule,
    // and its paint that is still on its way is worth a moment (see PaintAsync); a page that has never painted from one
    // draws nothing for its seeks.
    private bool _barrierPaintSeen;

    private readonly record struct PaintRecord(long Stamp, string Doc, long Epoch);

    private readonly record struct WatchState(string Doc, long Epoch, bool Stable, string Cause = "");

    private sealed record QuerySeekState(double Time, string Variables, double? Duration, string[] Warnings, WatchState Watch, long TimeoutTicks);

    public PageSession(PageOptions options)
    {
        _options = options;
        _files = new PageFiles(options.RootDirectory, options.EntryFile);
        _client = new PageClient(this);
        _observer = new DevToolsObserver(this);
    }

    public PageFiles Files => _files;

    // The picture behind the clips of the render that is being drawn; served to the page while its script reads it.
    private PageBackdrop? _backdrop;

    PageBackdrop? IPageEvents.ActiveBackdrop => Volatile.Read(ref _backdrop);

    // Takes the picture away after the frame. A page that could not be reached to say so is a fault of the render that follows.
    private async Task RemoveBackdropAsync()
    {
        try
        {
            await EvaluateAsync(RemoveBackdropScript, awaitPromise: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            _warnings.Add("the picture behind the clips could not be taken away: " + ex.Message);
        }
    }

    public cef_rect_t ViewRect => new() { x = 0, y = 0, width = _options.Width, height = _options.Height };

    public float DeviceScaleFactor => _options.DeviceScaleFactor;

    public int PixelWidth => (int)Math.Round(_options.Width * (double)_options.DeviceScaleFactor);

    public int PixelHeight => (int)Math.Round(_options.Height * (double)_options.DeviceScaleFactor);

    public bool IsFaulted => _fault is not null;

    /// <summary>
    /// The page's own length in seconds (<c>window.__hf.duration</c>) as it said it last: when it was opened, and after each seek that a
    /// request made, which is where a page that loads again for new variables says the length that comes from them. Null where it gives none.
    /// </summary>
    public double? Duration { get; private set; }

    public bool HasFrameContract { get; private set; }

    // ---- opening and closing ----

    public async Task<PageInfo> OpenAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!File.Exists(Path.Combine(_files.RootDirectory, _files.EntryFile.Replace('/', Path.DirectorySeparatorChar))))
        {
            throw new FileNotFoundException("The page's HTML file does not exist.", Path.Combine(_files.RootDirectory, _files.EntryFile));
        }

        _created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        CreateBrowser();
        await WaitAsync(_created.Task, ct, _options.ReadyTimeout, "the browser to be created");

        // The blank page the browser starts on loads first; wait it out so the load below is the page's own.
        if (BrowserIsLoading())
        {
            await WaitAsync(_load.Task, ct, _options.ReadyTimeout, "the blank page");
        }

        await CallAsync("Page.enable", "{}", ct);
        await CallAsync("Runtime.enable", "{}", ct);
        await AddScriptAsync(IsolationScript, ct);
        await AddScriptAsync(VariableBindingScript, ct);
        if (s_watchChanges)
        {
            await AddScriptAsync(ChangeWatchScript, ct);
        }

        await AddScriptAsync(PageHelpersScript, ct);
        await InstallBootstrapAsync(_options.VariablesJson, ct);

        PageInfo info = await LoadAsync(ct);
        Duration = info.Duration;
        HasFrameContract = info.HasFrameContract;
        return info with { LoadMilliseconds = watch.Elapsed.TotalMilliseconds, SharedTextureKind = _exporter?.Kind };
    }

    private async Task<PageInfo> LoadAsync(CancellationToken ct)
    {
        _warnings.BeginLoad();
        _load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await CallAsync("Page.navigate", $"{{\"url\":{JsonSerializer.Serialize(_files.EntryUrl)}}}", ct);
        bool loaded = await WaitAsync(_load.Task, ct, _options.ReadyTimeout, "the page to load");
        if (!loaded)
        {
            throw new InvalidOperationException($"The page could not be loaded: {_fault ?? "unknown error"}.");
        }

        PageInfo info = await WaitForFrameContractAsync(ct);
        // What the page said while it loaded, and what its frame contract was missing: both are said once with the first frame that
        // draws the page, and in that order, so that the cause is before the symptom.
        return info with { Warnings = _warnings.CompleteLoad(info.Warnings) };
    }

    private async Task<PageInfo> WaitForFrameContractAsync(CancellationToken ct)
    {
        var warnings = new List<string>();
        var watch = Stopwatch.StartNew();
        // A page that defines the contract does so while it loads. One that has not by the time it has loaded and a
        // moment has passed does not define it at all; it is drawn as it is, with a warning.
        TimeSpan grace = TimeSpan.FromMilliseconds(Math.Min(1500, _options.ReadyTimeout.TotalMilliseconds));
        bool hasSeek = false;
        bool ready = false;
        double? duration = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement state = await EvaluateAsync(ReadyScript, awaitPromise: false, ct);
            if (state.TryGetProperty("error", out JsonElement error))
            {
                throw new InvalidOperationException($"The page failed to start: {error.GetString()}");
            }

            hasSeek = state.TryGetProperty("hasSeek", out JsonElement hs) && hs.GetBoolean();
            duration = state.TryGetProperty("duration", out JsonElement du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : null;
            ready = state.TryGetProperty("ready", out JsonElement rd) && rd.GetBoolean();
            if (ready)
            {
                break;
            }

            bool complete = state.TryGetProperty("complete", out JsonElement cp) && cp.GetBoolean()
                && state.TryGetProperty("url", out JsonElement url) && _files.IsPageUrl(url.GetString());
            TimeSpan limit = hasSeek ? _options.ReadyTimeout : grace;
            // After the document loaded, an explicit zero can be the result of the supplied variables.
            // A missing duration can still arrive from an asynchronous setup.
            if (complete && (watch.Elapsed >= limit || (hasSeek && duration == 0)))
            {
                warnings.Add(hasSeek
                    ? "window.__hf.duration did not become greater than 0; the page is drawn as it is."
                    : "The page does not define window.__hf; it is drawn as it is, without seeking.");
                break;
            }

            if (watch.Elapsed >= _options.ReadyTimeout)
            {
                warnings.Add("The page did not finish loading in time; it is drawn as it is.");
                break;
            }

            await Task.Delay(10, ct);
        }

        JsonElement declarations = await EvaluateAsync(DeclarationsScript, awaitPromise: false, ct);
        string? declarationsJson = declarations.ValueKind == JsonValueKind.Array && declarations.GetArrayLength() > 0
            ? declarations.GetRawText()
            : null;
        // Whether the page keeps the whole contract, a seek and a duration above zero, and not whether it has a seek: a page that
        // gave up waiting for its duration is drawn as it is, and says so.
        return new PageInfo(ready, duration, declarationsJson, warnings, 0);
    }

    public async Task CloseAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        foreach (TaskCompletionSource<JsonDocument> waiter in _pending.Values)
        {
            waiter.TrySetException(new OperationCanceledException("The page was closed."));
        }

        _pending.Clear();
        _paint?.TrySetException(new OperationCanceledException("The page was closed."));
        if (BeginClose())
        {
            await Task.WhenAny(_closed!.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        ReleaseHostObjects();
        if (s_checkReferences)
        {
            WorkerLog.Information($"browser released by CEF: {await WaitForSoleReferenceAsync()}");
        }

        ReleaseBrowser();

        _observer.Release();
        _client.ReleaseAll();
        _exporter?.Dispose();
        _exporter = null;
    }

    // CEF drops its own references to the browser some turns after it has closed; what is left then is ours, and what a callback kept.
    private async Task<bool> WaitForSoleReferenceAsync()
    {
        var waited = Stopwatch.StartNew();
        while (!HasSoleReference())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(3))
            {
                return false;
            }

            await Task.Delay(20);
        }

        return true;
    }

    private unsafe bool HasSoleReference() => _browser == null || _browser->@base.has_one_ref(&_browser->@base) != 0;

    // ---- frames ----

    /// <summary>
    /// Draws the page at <paramref name="seconds"/> into <paramref name="destination"/>, whose size is
    /// <see cref="PixelWidth"/> × <see cref="PixelHeight"/> pixels of 4 bytes each.
    /// </summary>
    public Task<PageFrameResult> RenderAsync(double seconds, string? variablesJson, nint destination, int capacity, CancellationToken ct)
        => RenderAsync(seconds, variablesJson, selection: null, destination, capacity, requirePixels: false, ct);

    /// <summary>
    /// Draws one clip of the composition, or the page without its clips (<paramref name="clipId"/> empty), as the frame above does the page.
    /// Where the page hands its frames over as textures of the GPU, the result names the texture and <paramref name="destination"/> is
    /// left alone, unless <paramref name="requirePixels"/> asks for the pixels.
    /// </summary>
    public Task<PageFrameResult> RenderAsync(
        double seconds, string? variablesJson, string? clipId, nint destination, int capacity, bool requirePixels, CancellationToken ct)
        => RenderAsync(seconds, variablesJson, ClipSelection.FromClipId(clipId), destination, capacity, requirePixels, ct);

    /// <summary>
    /// Draws the parts of the composition that <paramref name="selection"/> names, in one render, composed by the page; null draws the
    /// whole page. The texture and the pixels are as for the overload with a clip id.
    /// </summary>
    public Task<PageFrameResult> RenderAsync(
        double seconds, string? variablesJson, ClipSelection? selection, nint destination, int capacity, bool requirePixels,
        CancellationToken ct)
        => RenderAsync(seconds, variablesJson, selection, destination, capacity, requirePixels, backdrop: null, ct);

    /// <summary>
    /// Draws the parts that <paramref name="selection"/> names over <paramref name="backdrop"/>, a picture of what is behind them: it is the
    /// bottom of the composition for this frame, so that a clip that blends with or filters what is behind it reads that. The page itself is
    /// not part of such a render, whose selection says what the clips are.
    /// </summary>
    public async Task<PageFrameResult> RenderAsync(
        double seconds, string? variablesJson, ClipSelection? selection, nint destination, int capacity, bool requirePixels,
        PageBackdrop? backdrop, CancellationToken ct)
        => await RenderAsync(seconds, variablesJson, selection, destination, capacity, requirePixels, backdrop, since: 0, ct);

    /// <summary>
    /// Draws the parts that <paramref name="selection"/> names as the render above does, unless <paramref name="since"/> is the stamp of
    /// the frame of the same parts that the page drew last, and the page is as it was then: nothing is drawn, and the result says so.
    /// </summary>
    /// <remarks>
    /// "As it was" is what the watch of the document says after the seek of this request (see <see cref="ChangeWatchScript"/>); a page that
    /// cannot be told gives no stamp, so that it is drawn every time. A render over a picture is never taken for another.
    /// </remarks>
    public async Task<PageFrameResult> RenderAsync(
        double seconds, string? variablesJson, ClipSelection? selection, nint destination, int capacity, bool requirePixels,
        PageBackdrop? backdrop, long since, CancellationToken ct)
    {
        if (_fault is not null)
        {
            throw new InvalidOperationException($"The page is no longer usable: {_fault}");
        }

        int needed = checked(PixelWidth * PixelHeight * 4);
        if (capacity < needed)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), $"The frame needs {needed} bytes.");
        }

        _warnings.BeginRender();
        // The host has opened the texture of the last frame before it asks for this one, and has a reference of its own to it.
        _exporter?.ReleaseExported();
        var watch = Stopwatch.StartNew();
        QuerySeekState? reusedQuery = _lastQuerySeek;
        _lastQuerySeek = null;

        await WaitUntilAsync(_quietAt);
        bool reloaded = await EnsureVariablesLoadedAsync(variablesJson, ct);
        // A reload for new variables captured its own load warnings; the renders after this one must not keep what the page
        // reported while this one was drawn.
        _warnings.ClearAfterLoad();
        bool reuseSeek = s_watchChanges
            && !reloaded
            && reusedQuery is not null
            && BitConverter.DoubleToInt64Bits(reusedQuery.Time) == BitConverter.DoubleToInt64Bits(seconds)
            && string.Equals(reusedQuery.Variables, EffectiveVariables(variablesJson), StringComparison.Ordinal);

        string selected = SerializeSelection(selection);
        bool applyIsolation = selection is not null || _isolationApplied;
        bool shouldProbe = backdrop is null && s_watchChanges;
        WatchState? state = await PrepareFrameAsync(
            seconds,
            applyIsolation,
            selected,
            shouldProbe,
            reuseSeek ? reusedQuery : null,
            ct);

        if (state is { Stable: true } stable
            && since != 0
            && _paints.TryGetValue(selected, out PaintRecord record)
            && record.Stamp == since
            && record.Epoch == stable.Epoch
            && string.Equals(record.Doc, stable.Doc, StringComparison.Ordinal))
        {
            return new PageFrameResult(
                PixelWidth, PixelHeight, watch.Elapsed.TotalMilliseconds, 0, _warnings.TakeFrameWarnings(), Stamp: since, Unchanged: true);
        }

        if (backdrop is not null)
        {
            if (backdrop.Width != PixelWidth || backdrop.Height != PixelHeight)
            {
                throw new ArgumentException(
                    $"The picture behind the clips is {backdrop.Width} by {backdrop.Height} pixels, and a frame of the page is {PixelWidth} by {PixelHeight}.",
                    nameof(backdrop));
            }

            // The page reads the picture while the script runs, and not after: it is served for that long.
            Volatile.Write(ref _backdrop, backdrop);
            try
            {
                string cssWidth = _options.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string cssHeight = _options.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await EvaluateAsync(
                    $"{InstallBackdropScript}{backdrop.Width},{backdrop.Height},{cssWidth},{cssHeight},{JsonSerializer.Serialize(_files.BackdropUrl)})",
                    awaitPromise: true,
                    ct);
            }
            finally
            {
                Volatile.Write(ref _backdrop, null);
            }
        }

        double seekMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        _target = destination;
        _targetCapacity = capacity;
        _paintedWidth = 0;
        _exported = null;
        _requirePixels = requirePixels;
        // Whether this seek changed the page from what was drawn last tells PaintAsync whether a frame is still coming
        // at all: the frame of a changed page can still be being drawn, while a page that is as it was drawn holds the
        // frame of this seek already. Only a state that the watch could read decides: a page that cannot be told has
        // its own clock, whose damage the barrier's frame carries either way.
        bool pageChanged = backdrop is not null
            || (state is { Stable: true } drawn
                && (!_paints.TryGetValue(selected, out PaintRecord lastPaint)
                    || lastPaint.Epoch != drawn.Epoch
                    || !string.Equals(lastPaint.Doc, drawn.Doc, StringComparison.Ordinal)));
        try
        {
            await PaintAsync(pageChanged, ct);
            await PrepareNextFrameAsync();
        }
        finally
        {
            _target = 0;
            if (backdrop is not null)
            {
                // What is behind the clips of one frame is not behind those of the next, and the page is asked for the same time again. The
                // picture is taken away once the begin frame that follows the frame is over: the page has nothing to commit for that one.
                await WaitUntilAsync(_quietAt);
                await RemoveBackdropAsync();
            }
        }

        double paintMs = watch.Elapsed.TotalMilliseconds;
        long stamp = 0;
        if (state is { Stable: true } painted)
        {
            if (_paints.Count >= MaxPaintRecords)
            {
                _paints.Clear();
            }

            stamp = ++_nextStamp;
            _paints[selected] = new PaintRecord(stamp, painted.Doc, painted.Epoch);
        }

        return new PageFrameResult(_paintedWidth, _paintedHeight, seekMs, paintMs, _warnings.TakeFrameWarnings(), _exported, stamp);
    }

    private string EffectiveVariables(string? variablesJson) => variablesJson ?? _loadedVariablesJson ?? "";

    private async Task<bool> EnsureVariablesLoadedAsync(string? variablesJson, CancellationToken ct)
    {
        // No variables in the request leaves the page as it is; an empty object sets every variable to its default.
        if (variablesJson is not null && !string.Equals(variablesJson, _loadedVariablesJson ?? "", StringComparison.Ordinal))
        {
            // A page reads its variables while it starts, so a new set starts it again.
            await ReloadAsync(variablesJson, ct);
            return true;
        }

        return false;
    }

    // Runs seek (or validates and reuses a saved QueryAsync seek when page state is unchanged), optional clip isolation
    // and optional change probe in a single CDP evaluation via the pre-installed __beutl helper.
    private async Task<WatchState?> PrepareFrameAsync(
        double seconds, bool applyIsolation, string selectedJson, bool shouldProbe, QuerySeekState? candidateReuse, CancellationToken ct)
    {
        string t = seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        string expr = candidateReuse is not null
            ? $"window.__beutl?window.__beutl.prepareFrame({t},false,{(applyIsolation ? "true" : "false")},{selectedJson},{(shouldProbe ? "true" : "false")},{JsonSerializer.Serialize(candidateReuse.Watch.Doc)},{candidateReuse.Watch.Epoch},{candidateReuse.TimeoutTicks}):null"
            : $"window.__beutl?window.__beutl.prepareFrame({t},true,{(applyIsolation ? "true" : "false")},{selectedJson},{(shouldProbe ? "true" : "false")},null,null,null):null";
        JsonElement result = await EvaluateAsync(expr, awaitPromise: true, ct);
        if (result.ValueKind == JsonValueKind.Object)
        {
            bool sought = !result.TryGetProperty("sought", out JsonElement soughtProp) || soughtProp.ValueKind != JsonValueKind.False;
            if (sought)
            {
                ReadSeek(result);
            }
            else if (candidateReuse is not null)
            {
                foreach (string warning in candidateReuse.Warnings)
                {
                    _warnings.Add(warning);
                }

                Duration = candidateReuse.Duration;
            }

            if (applyIsolation)
            {
                _isolationApplied = result.TryGetProperty("isolated", out JsonElement iso) && iso.ValueKind == JsonValueKind.True;
            }

            return shouldProbe && result.TryGetProperty("probe", out JsonElement probe) ? ReadProbe(probe) : null;
        }

        // Fallback if the pre-installed helper is absent.
        ReadSeek(await EvaluateAsync(SeekScript + t + ")", awaitPromise: true, ct));
        if (applyIsolation)
        {
            await EvaluateAsync(WatchBegin + IsolationStyleScript + selectedJson + ")" + WatchEnd, awaitPromise: false, ct);
            _isolationApplied = selectedJson != "null";
        }

        return shouldProbe ? await ProbeAsync(ct) : null;
    }

    // The watch of the document says whether it is as it was at the question before. Null where there is no watch, which is a page
    // that replaced it or a document that was not made for it: that page is drawn every time.
    private async Task<WatchState?> ProbeAsync(CancellationToken ct)
    {
        try
        {
            JsonElement answer = await EvaluateAsync(ProbeScript, awaitPromise: false, ct);
            return ReadProbe(answer);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private WatchState? ReadProbe(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            bool stable = answer.GetProperty("stable").GetBoolean();
            string cause = answer.TryGetProperty("cause", out JsonElement causeValue) && causeValue.ValueKind == JsonValueKind.String
                ? causeValue.GetString() ?? ""
                : "";
            if (s_trace)
            {
                string said = stable
                    ? $"the page is as it was: {(cause is { Length: > 0 } ? "no, " + cause : "yes")}"
                    : $"the page cannot be told to be as it was: {answer.GetProperty("why").GetString()}";
                WorkerLog.Information(said);
                _warnings.Add(said);
            }

            return new WatchState(answer.GetProperty("doc").GetString() ?? "", answer.GetProperty("epoch").GetInt64(), stable, cause);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    // Puts the page at the time, with the variables, and waits for what the seek leaves pending.
    private async Task SeekAsync(double seconds, string? variablesJson, CancellationToken ct)
    {
        // The begin frame that went out after the last frame is over before the page is changed again (see PrepareNextFrameAsync).
        await WaitUntilAsync(_quietAt);
        await EnsureVariablesLoadedAsync(variablesJson, ct);

        string t = seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        ReadSeek(await EvaluateAsync($"window.__beutl?window.__beutl.seek({t}):{SeekScript}{t})", awaitPromise: true, ct));
    }

    // What a seek says: that the page's seek threw, and the length that the page has when it is over.
    private void ReadSeek(JsonElement seek)
    {
        if (seek.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (seek.TryGetProperty("failure", out JsonElement failure) && failure.ValueKind == JsonValueKind.String)
        {
            _warnings.Add("seek threw: " + failure.GetString());
        }

        Duration = seek.TryGetProperty("duration", out JsonElement duration) && duration.ValueKind == JsonValueKind.Number
            ? duration.GetDouble()
            : null;
        HasFrameContract = Duration > 0 && seek.TryGetProperty("hasSeek", out JsonElement hasSeek) && hasSeek.GetBoolean();
    }

    private static string SerializeSelection(ClipSelection? selection)
    {
        if (selection is null)
        {
            return "null";
        }

        var builder = new StringBuilder("{\"page\":").Append(selection.IncludePage ? "true" : "false").Append(",\"clips\":[");
        for (int i = 0; i < selection.ClipIds.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(JsonSerializer.Serialize(selection.ClipIds[i]));
        }

        return builder.Append("]}").ToString();
    }

    /// <summary>
    /// Says where the browser paints each top-level timed clip of the page at <paramref name="seconds"/>: the page is put at the time,
    /// and the browser is asked for the paint order of the boxes it holds, which counts the stacking contexts and z-indexes of the page.
    /// Nothing is painted.
    /// </summary>
    public async Task<IReadOnlyList<PageClipFact>> QueryAsync(
        double seconds, string? variablesJson, bool includeStyles, CancellationToken ct)
    {
        if (_fault is not null)
        {
            throw new InvalidOperationException($"The page is no longer usable: {_fault}");
        }

        _warnings.BeginAuxiliaryQuery();
        _lastQuerySeek = null;
        await WaitUntilAsync(_quietAt);
        await EnsureVariablesLoadedAsync(variablesJson, ct);
        // A reload for new variables leaves its own load warnings for the next frame; what the query said is not the frame's.
        _warnings.ClearAfterLoad();

        string t = seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        bool clearIsolation = _isolationApplied;
        string expr = $"window.__beutl?window.__beutl.prepareQuery({t},{(clearIsolation ? "true" : "false")},{(includeStyles ? "true" : "false")},{(s_watchChanges ? "true" : "false")}):null";
        JsonElement prepared = await EvaluateAsync(expr, awaitPromise: true, ct);

        List<string> ids;
        JsonElement stylesElement = default;
        bool hasStylesElement = false;
        if (prepared.ValueKind == JsonValueKind.Object)
        {
            ReadSeek(prepared);
            if (clearIsolation)
            {
                _isolationApplied = false;
            }

            if (s_watchChanges
                && prepared.TryGetProperty("probe", out JsonElement queryProbe)
                && ReadProbe(queryProbe) is { Stable: true } stableQuery
                && prepared.TryGetProperty("timeoutTicks", out JsonElement ticksProp)
                && ticksProp.TryGetInt64(out long timeoutTicks)
                && timeoutTicks >= 0)
            {
                _lastQuerySeek = new QuerySeekState(seconds, EffectiveVariables(variablesJson), Duration, _warnings.ToArray(), stableQuery, timeoutTicks);
            }

            if (!prepared.TryGetProperty("ids", out JsonElement foundIds) || foundIds.ValueKind != JsonValueKind.Array || foundIds.GetArrayLength() == 0)
            {
                return [];
            }

            ids = new List<string>(foundIds.GetArrayLength());
            foreach (JsonElement id in foundIds.EnumerateArray())
            {
                if (id.GetString() is { Length: > 0 } text)
                {
                    ids.Add(text);
                }
            }

            if (includeStyles && prepared.TryGetProperty("styles", out JsonElement st) && st.ValueKind == JsonValueKind.Array)
            {
                stylesElement = st;
                hasStylesElement = true;
            }
        }
        else
        {
            ReadSeek(await EvaluateAsync(SeekScript + t + ")", awaitPromise: true, ct));
            if (_isolationApplied)
            {
                await EvaluateAsync(WatchBegin + IsolationStyleScript + "null)" + WatchEnd, awaitPromise: false, ct);
                _isolationApplied = false;
            }

            JsonElement found = await EvaluateAsync(ClipIdsScript, awaitPromise: false, ct);
            if (found.ValueKind != JsonValueKind.Array || found.GetArrayLength() == 0)
            {
                return [];
            }

            ids = new List<string>(found.GetArrayLength());
            foreach (JsonElement id in found.EnumerateArray())
            {
                if (id.GetString() is { Length: > 0 } text)
                {
                    ids.Add(text);
                }
            }
        }

        using JsonDocument snapshot = await CallAsync(
            "DOMSnapshot.captureSnapshot", "{\"computedStyles\":[],\"includePaintOrder\":true}", ct);
        IReadOnlyList<PageClipFact> facts = PageSessionSupport.ReadPaintOrder(snapshot.RootElement.GetProperty("result"), ids);
        if (!includeStyles || facts.Count == 0)
        {
            return facts;
        }

        if (hasStylesElement)
        {
            return WithStyles(facts, stylesElement);
        }

        JsonElement styles = await EvaluateAsync(ClipStylesScript + JsonSerializer.Serialize(ids) + ")", awaitPromise: false, ct);
        return styles.ValueKind == JsonValueKind.Array ? WithStyles(facts, styles) : facts;
    }

    // The facts with what each clip's style says, matched by id; a clip whose element the script did not find has none.
    private static IReadOnlyList<PageClipFact> WithStyles(IReadOnlyList<PageClipFact> facts, JsonElement styles)
    {
        var byId = new Dictionary<string, PageClipStyle>(StringComparer.Ordinal);
        foreach (JsonElement item in styles.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out JsonElement id) || id.GetString() is not { } name)
            {
                continue;
            }

            byId[name] = new PageClipStyle(
                StringOf(item, "blend") is { Length: > 0 } blend ? blend : "normal",
                StringOf(item, "backdrop"),
                item.TryGetProperty("opacity", out JsonElement opacity) && opacity.ValueKind == JsonValueKind.Number ? opacity.GetDouble() : 1,
                Numbers(item, "box"),
                Numbers(item, "radii"),
                Flag(item, "backdropRoot"),
                Flag(item, "shaped"),
                Flag(item, "descendantBlend"),
                Flag(item, "descendantBackdrop"));
        }

        var result = new List<PageClipFact>(facts.Count);
        foreach (PageClipFact fact in facts)
        {
            result.Add(byId.TryGetValue(fact.Id, out PageClipStyle? style) ? fact with { Style = style } : fact);
        }

        return result;
    }

    private static string StringOf(JsonElement item, string name)
        => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Flag(JsonElement item, string name)
        => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static double[] Numbers(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var numbers = new double[value.GetArrayLength()];
        int i = 0;
        foreach (JsonElement number in value.EnumerateArray())
        {
            numbers[i++] = number.ValueKind == JsonValueKind.Number ? number.GetDouble() : 0;
        }

        return numbers;
    }

    /// <summary>
    /// <summary>
    /// Says where the browser lays out some elements of the page at <paramref name="seconds"/>, and what it does to them, without
    /// drawing the page.
    /// </summary>
    public async Task<PageMeasureResult> MeasureClipsAsync(
        double seconds, string? variablesJson, IReadOnlyList<string> clipIds, CancellationToken ct)
    {
        if (_fault is not null)
        {
            throw new InvalidOperationException($"The page is no longer usable: {_fault}");
        }

        _warnings.BeginAuxiliaryQuery();
        _lastQuerySeek = null;
        if (variablesJson is not null && !string.Equals(variablesJson, _loadedVariablesJson ?? "", StringComparison.Ordinal))
        {
            await ReloadAsync(variablesJson, ct);
            // A reload for new variables leaves its own load warnings for the next frame; what the measure said is not the frame's.
            _warnings.ClearAfterLoad();
        }

        string t = seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        ReadSeek(await EvaluateAsync(SeekScript + t + ")", awaitPromise: true, ct));

        // A clip that was drawn alone before is measured as the page has it.
        if (_isolationApplied)
        {
            await EvaluateAsync(WatchBegin + IsolationStyleScript + "null)" + WatchEnd, awaitPromise: false, ct);
            _isolationApplied = false;
        }

        JsonElement measured = await EvaluateAsync(MeasureScript + JsonSerializer.Serialize(clipIds) + ")", awaitPromise: false, ct);
        var clips = new List<PageClipMeasure>();
        if (measured.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in measured.EnumerateArray())
            {
                clips.Add(new PageClipMeasure(
                    Text(item, "clipId"),
                    Flag(item, "found"),
                    Text(item, "tag"),
                    Flag(item, "visible"),
                    Numbers(item, "box"),
                    Numbers(item, "matrix"),
                    Numbers(item, "content"),
                    Text(item, "objectFit"),
                    Text(item, "objectPosition"),
                    item.TryGetProperty("opacity", out JsonElement opacity) && opacity.ValueKind == JsonValueKind.Number ? opacity.GetDouble() : 1,
                    Number(item, "naturalWidth"),
                    Number(item, "naturalHeight"),
                    item.TryGetProperty("unsupported", out JsonElement bad) && bad.ValueKind == JsonValueKind.Array
                        ? [.. bad.EnumerateArray().Select(x => x.GetString() ?? "")]
                        : []));
            }
        }

        return new PageMeasureResult(clips, _warnings.ToArray());

        static string Text(JsonElement e, string name)
            => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        static bool Flag(JsonElement e, string name)
            => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.True;

        static double Number(JsonElement e, string name)
            => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        static double[] Numbers(JsonElement e, string name)
            => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Array
                ? [.. v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0)]
                : [];
    }

    private async Task ReloadAsync(string? variablesJson, CancellationToken ct)
    {
        await InstallBootstrapAsync(variablesJson, ct);
        PageInfo page = await LoadAsync(ct);
        foreach (string warning in page.Warnings)
        {
            _warnings.Add(warning);
        }

        // A new document has none of the style the old one had, and is none of the states that frames were drawn for.
        _isolationApplied = false;
        _lastQuerySeek = null;
        _paints.Clear();
    }

    // The script that runs in every document before its own scripts do. A set of values is one script; the one before it goes.
    private async Task InstallBootstrapAsync(string? variablesJson, CancellationToken ct)
    {
        // Built first: values that are not an object leave the page as it was.
        string source = PageSessionSupport.BuildBootstrap(variablesJson);
        if (_bootstrapId is not null)
        {
            using JsonDocument removed = await CallAsync(
                "Page.removeScriptToEvaluateOnNewDocument", $"{{\"identifier\":{JsonSerializer.Serialize(_bootstrapId)}}}", ct);
        }

        _bootstrapId = await AddScriptAsync(source, ct);
        _loadedVariablesJson = variablesJson;
    }

    private async Task<string?> AddScriptAsync(string source, CancellationToken ct)
    {
        using JsonDocument added = await CallAsync(
            "Page.addScriptToEvaluateOnNewDocument", $"{{\"source\":{JsonSerializer.Serialize(source)}}}", ct);
        return added.RootElement.GetProperty("result").GetProperty("identifier").GetString();
    }

    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs run without CEF.")]
    private async Task PaintAsync(bool pageChanged, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();

        // For a page whose picture does not move, the paint of the barrier's begin frame is the frame of this seek
        // (#5958): one begin frame commits, activates and draws what the seek changed (see CefHost), where the frame the
        // browser holds can still be the one before while a large picture the seek changed to is being drawn. So the
        // paints are taken from here on, and the frame the browser holds is asked for only when the barrier drew nothing.
        // The paints of a page whose picture moves are not taken for the frame at all: its browser can be stuck on a
        // frame and got going again, where the paint that arrives is the picture that was active before the seek, and a
        // frame that the page has nothing to draw for draws nothing at all; its frame is the one that the browser holds,
        // which the loop below asks for (#5826, #5931).
        int drop = s_dropRefreshes;
        TaskCompletionSource? barrierPaints = _movingPicture
            ? null
            : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _paint = barrierPaints;
        _testDropPaints = drop;
        if (drop > 0)
        {
            drop--;
        }

        // A browser that was got going again has dropped the frame it was drawing, and the barrier can be over before the frame of the
        // seek is drawn: a second one says that it is.
        bool restarted = await RunBarrierAsync(deadline, ct);
        if (restarted)
        {
            await RunBarrierAsync(deadline, ct);
        }

        try
        {
            if (barrierPaints is { Task.IsCompleted: true })
            {
                _barrierPaintSeen = true;
                await barrierPaints.Task;
                // The frames that come now are not for anybody: they are lent and gone.
                _paint = null;
                return;
            }

            // What the watch could not say before the frame, it is asked now that the barrier has run the frame's animation
            // callbacks: a seek that leaves its write to one of them has written during the barrier, where the question
            // before saw only a page that could not be told. A state that is told and says why it changed means the frame
            // of the seek is still coming. A page that still cannot be told draws by its own clock, whose frame the barrier
            // carried, or that has drawn nothing, which the frame the browser holds serves.
            if (!pageChanged && barrierPaints is not null)
            {
                WatchState? after = await ProbeAsync(ct);
                pageChanged = after is { Stable: true, Cause.Length: > 0 };
            }

            // A page whose frames carry damage paints from the barrier as a rule, and the paint of this frame can be a
            // moment behind the barrier: the frame the browser holds is asked for only after that moment, since it would
            // answer with the frame before it (#5958). A page that has never painted from a barrier is not kept waiting.
            if (!pageChanged && barrierPaints is not null && _barrierPaintSeen)
            {
                double moment = Math.Min(50, Math.Max(0, (_options.FrameTimeout - deadline.Elapsed).TotalMilliseconds));
                if (moment > 0)
                {
                    try
                    {
                        await WaitAsync(barrierPaints.Task, ct, TimeSpan.FromMilliseconds(moment), "the frame of the seek");
                        // The frames that come now are not for anybody: they are lent and gone.
                        _paint = null;
                        return;
                    }
                    catch (TimeoutException) when (barrierPaints.Task.IsCompleted)
                    {
                        // The paint answered after the wait ran out and before this code ran: it is the frame that was asked for.
                        await barrierPaints.Task;
                        _paint = null;
                        return;
                    }
                    catch (TimeoutException)
                    {
                        // The paint did not come in the moment: the frame the browser holds is asked for, as the loop below does.
                        _paint = null;
                    }
                }
            }

            // The barrier is over and its frame drew nothing yet. Where the seek changed the page from what was drawn
            // last, that frame can still be being drawn (a large picture is decoded and rastered first), and asking for
            // the frame the browser holds now would answer with the one before it (#5958): its paint is waited for a
            // while first. Where the page is as it was drawn, it will draw nothing more, and the frame the browser holds
            // is already the one of this seek.
            if (pageChanged && barrierPaints is not null)
            {
                double pending = Math.Min(1000, Math.Max(0, (_options.FrameTimeout - deadline.Elapsed).TotalMilliseconds));
                if (pending > 0)
                {
                    try
                    {
                        await WaitAsync(barrierPaints.Task, ct, TimeSpan.FromMilliseconds(pending), "the frame of the seek");
                        // The frames that come now are not for anybody: they are lent and gone.
                        _paint = null;
                        return;
                    }
                    catch (TimeoutException) when (barrierPaints.Task.IsCompleted)
                    {
                        // The paint answered after the wait ran out and before this code ran: it is the frame that was asked for.
                        await barrierPaints.Task;
                        _paint = null;
                        return;
                    }
                    catch (TimeoutException)
                    {
                        // A page whose seek changes nothing that shows still changed its document: its frame is not
                        // coming, and the frame the browser holds is the one to take, as the loop below asks for it.
                        _paint = null;
                    }
                }
            }

            // Where the browser was got going again, the frame that it was stuck on draws once it goes on, and its
            // picture is the one that was active before the seek: for a page whose picture moves, that first paint is
            // skipped, and the frame that is asked for after it is the one of this seek.
            bool skipFirstPaint = restarted && _movingPicture;
            double wait = 25;
            while (true)
            {
                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _paint = waiter;
                _testDropPaints = drop;
                if (drop > 0)
                {
                    drop--;
                }

                RequestRefresh();
                try
                {
                    await WaitAsync(waiter.Task, ct, TimeSpan.FromMilliseconds(wait), "a frame");
                    if (skipFirstPaint)
                    {
                        skipFirstPaint = false;
                        // The frames that come now are not for anybody: they are lent and gone.
                        _paint = null;
                        continue;
                    }

                    // The frames that come now are not for anybody: they are lent and gone.
                    _paint = null;
                    return;
                }
                catch (TimeoutException) when (deadline.Elapsed < _options.FrameTimeout)
                {
                    // A capture that is slow and not dropped can have answered after the wait ran out and before this code ran. That answer
                    // is the frame that was asked for: take it instead of asking again, which would copy two frames for one render into textures.
                    if (waiter.Task.IsCompleted)
                    {
                        await waiter.Task;
                        _paint = null;
                        return;
                    }

                    _paint = null;
                    RequestFrame();
                    if (s_trace)
                    {
                        _warnings.Add($"the browser's frame did not come within {wait} ms; it was asked for again");
                    }

                    wait = Math.Min(250, wait * 2);
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"The page did not paint within {_options.FrameTimeout.TotalSeconds:0.#} seconds.");
                }
            }
        }
        finally
        {
            _testDropPaints = 0;
        }
    }

    // Asks the browser for the frame it holds again; the paint comes back without a begin frame.
    private unsafe void RequestRefresh()
    {
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] refresh");
        }

        _host->invalidate(_host, PaintElementView);
    }

    // Animated GIF and WebP pages need a compositor turn between seeks (#5826): the begin frame that goes out after
    // the frame is one, and it is waited for below, so that its paint is not on its way when the next seek asks for
    // its own (#5931).
    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs run without CEF.")]
    private async Task PrepareNextFrameAsync()
    {
        if (!_movingPicture)
        {
            return;
        }

        await WaitUntilAsync(Stopwatch.GetTimestamp() + s_captureGapTicks);
        if (_closing)
        {
            // The frame is taken, and a page that is closed has no use for the begin frame that follows it. The worker closes a page without
            // waiting for the render that is under way, and a close takes the browser's host with it.
            return;
        }

        RequestFrame();
        // The begin frame that went out draws the picture's next step, and its paint comes when nobody waits for it:
        // taken by nobody here, it would land in the paints that the next seek waits on, where the picture of the step
        // before it is what a frame of this seek is then answered with (#5931). It is waited for a moment, so that the
        // next seek starts with nothing on its way; a page that has nothing more to draw is not held long, and a frame
        // that is stuck is got going again by the barrier of the seek that follows (see RunBarrierAsync).
        int drawn = _paintCount;
        long giveUpAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();
        while (!_closing && _paintCount == drawn && Stopwatch.GetTimestamp() < giveUpAt)
        {
            await Task.Yield();
        }

        long now = Stopwatch.GetTimestamp();
        _quietAt = now + Stopwatch.Frequency / 1000;
        if (s_trace)
        {
            _warnings.Add("a begin frame follows the frame: the page shows a picture that moves");
        }
    }

    // Lets the milliseconds go by until the time that Stopwatch.GetTimestamp gives; where it is past, it does not wait. The loop turns as
    // fast as it can meanwhile, and gives CEF its turns (a loop that is not busy leaves CEF to its own timer, which is far too long).
    private static async Task WaitUntilAsync(long timestamp)
    {
        if (Stopwatch.GetTimestamp() >= timestamp)
        {
            return;
        }

        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();
        while (Stopwatch.GetTimestamp() < timestamp)
        {
            await Task.Yield();
        }
    }

    // Run the page's animation callbacks before requesting the compositor capture. A restarted
    // browser can drop an in-flight update, so its caller repeats the barrier after recovery.
    private async Task<bool> RunBarrierAsync(Stopwatch deadline, CancellationToken ct)
    {
        Task<JsonElement> barrier = EvaluateAsync(BarrierScript, awaitPromise: true, ct);
        // Only a page that shows a picture that moves can be stuck by it (see PrepareNextFrameAsync), and only that page is looked after: a frame
        // of any other page that takes long is a slow one, which no restart would help. A frame of a page takes milliseconds, so one that is
        // not over by now is stuck, unless the page is a slow one, which shows in the longest barrier it has had.
        long stuckAfter = !_movingPicture || s_stuckAfterMilliseconds == 0
            ? 0
            : Math.Min(Math.Max(s_stuckAfterMilliseconds, 4 * _slowestBarrierMilliseconds), (long)(_options.FrameTimeout.TotalMilliseconds / 4));
        // The barrier is timed from where it starts, or from where the browser was got going again, and the check for a frame that is stuck
        // from the last time that it was made.
        long started = Stopwatch.GetTimestamp();
        long checkedAt = started;
        long nextBeginFrameAt = 0;
        long beginFrameInterval = Math.Max(1, Stopwatch.Frequency / 4000); // 0.25 ms
        bool restarted = false;
        int turns = 0;
        while (!barrier.IsCompleted)
        {
            turns++;
            // A begin frame that is sent while the last one is unfinished is dropped; pacing avoids hammering CEF thousands of times per frame.
            long now = Stopwatch.GetTimestamp();
            if (now >= nextBeginFrameAt)
            {
                RequestFrame();
                nextBeginFrameAt = now + beginFrameInterval;
            }

            await Task.Yield();
            if (deadline.Elapsed >= _options.FrameTimeout)
            {
                throw new TimeoutException($"The page did not run an animation frame within {_options.FrameTimeout.TotalSeconds:0.#} seconds.");
            }

            // Once for a barrier: a slow frame that is hidden and shown again is not got going by it, it starts again.
            if (stuckAfter > 0 && !restarted && Stopwatch.GetElapsedTime(checkedAt).TotalMilliseconds >= stuckAfter)
            {
                // A page that runs a script of its own that takes long is a slow one, and does not answer: no restart helps it (the browser
                // starts the frame again). A frame that is stuck on the compositor has nothing to run in the page, which answers.
                if (!await PageAnswersAsync(TimeSpan.FromMilliseconds(20)))
                {
                    checkedAt = Stopwatch.GetTimestamp();
                    continue;
                }

                // The frame can have ended while the page was asked: it was a slow one, and not stuck, and has nothing to be got going.
                if (barrier.IsCompleted)
                {
                    continue;
                }

                if (!_restartLogged)
                {
                    _restartLogged = true;
                    WorkerLog.Warning(
                        $"The page's browser did not finish a frame within {stuckAfter} ms, as one that draws a picture that moves does when its compositor has two trees at once (#5826); it was hidden and shown again to go on. This is said once for a page.");
                }

                GetGoingAgain();
                restarted = true;
                started = Stopwatch.GetTimestamp();
                if (s_trace)
                {
                    _warnings.Add("the browser was hidden and shown again to go on");
                }
            }
        }

        await barrier;
        // What the barrier took after the last time that the browser was got going again: a frame that was stuck takes a few milliseconds
        // then, and a slow page takes what it always takes, so that its next frames are not taken for stuck ones.
        _slowestBarrierMilliseconds = Math.Max(_slowestBarrierMilliseconds, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] barrier done after {turns} turns, {deadline.Elapsed.TotalMilliseconds:0.0} ms");
        }

        return restarted;
    }

    // ---- DevTools ----

    // Whether the page's main thread answers a call within the time. A call waits for the script that the page is running, so a page that
    // runs one that takes long does not (a thread that is free answers in a few milliseconds); a browser that is stuck on its compositor has
    // nothing to run, and does. An answer that comes late is dropped.
    private async Task<bool> PageAnswersAsync(TimeSpan within)
    {
        int id = ++_messageId;
        var waiter = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        var asked = Stopwatch.StartNew();
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes($"{{\"id\":{id},\"method\":\"Runtime.evaluate\",\"params\":{{\"expression\":\"0\"}}}}");
            if (!SendDevToolsMessage(bytes) || await Task.WhenAny(waiter.Task, Task.Delay(within)) != waiter.Task)
            {
                if (s_trace)
                {
                    WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] the page did not answer within {asked.Elapsed.TotalMilliseconds:0.0} ms");
                }

                return false;
            }

            (await waiter.Task).Dispose();
            // The wait named the answer, and the clock can say that it took longer than the time all the same: where this thread, or the timer
            // of the wait, was kept from the processor, the answer can get in before a delay that ran out late. A page that was busy for most
            // of the time then looks like one that is free, which is the signature of a frame that is stuck (a slow page was taken for one
            // that is stuck now and then, with the machine loaded). An answer that was not taken within the time is not one.
            bool inTime = asked.Elapsed <= within;
            if (s_trace)
            {
                WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] the page answered in {asked.Elapsed.TotalMilliseconds:0.0} ms{(inTime ? "" : ", which is late")}");
            }

            return inTime;
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private async Task<JsonElement> EvaluateAsync(string expression, bool awaitPromise, CancellationToken ct)
    {
        string parameters = $"{{\"expression\":{JsonSerializer.Serialize(expression)},\"awaitPromise\":{(awaitPromise ? "true" : "false")},\"returnByValue\":true}}";
        using JsonDocument document = await CallAsync("Runtime.evaluate", parameters, ct);
        JsonElement result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("exceptionDetails", out JsonElement details))
        {
            string text = details.TryGetProperty("exception", out JsonElement exception)
                && exception.TryGetProperty("description", out JsonElement description)
                    ? description.GetString() ?? "script error"
                    : details.GetProperty("text").GetString() ?? "script error";
            throw new InvalidOperationException(text);
        }

        return result.GetProperty("result").TryGetProperty("value", out JsonElement value) ? value.Clone() : default;
    }

    private async Task<JsonDocument> CallAsync(string method, string parametersJson, CancellationToken ct)
    {
        int id = ++_messageId;
        var waiter = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        byte[] bytes = Encoding.UTF8.GetBytes($"{{\"id\":{id},\"method\":\"{method}\",\"params\":{parametersJson}}}");
        if (!SendDevToolsMessage(bytes))
        {
            _pending.Remove(id);
            throw new InvalidOperationException($"The DevTools message {method} could not be sent.");
        }

        using CefMainThread.BusyScope busy = CefMainThread.Current!.Busy();
        try
        {
            JsonDocument answer;
            try
            {
                answer = await WaitAsync(waiter.Task, ct, _options.FrameTimeout, method);
            }
            catch (TimeoutException ex)
            {
                // A page that does not answer in time is stuck (a script that never ends), and every later call would wait too.
                _fault = ex.Message;
                throw;
            }

            if (answer.RootElement.TryGetProperty("error", out JsonElement error))
            {
                string message = error.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : error.GetRawText();
                answer.Dispose();
                throw new InvalidOperationException($"{method}: {message}");
            }

            return answer;
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken ct, TimeSpan timeout, string what)
    {
        await WaitAsync((Task)task, ct, timeout, what);
        return await task;
    }

    private static async Task WaitAsync(Task task, CancellationToken ct, TimeSpan timeout, string what)
    {
        if (task.IsCompleted)
        {
            await task;
            return;
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task delay = Task.Delay(timeout, delayCancellation.Token);
        Task finished = await Task.WhenAny(task, delay);
        if (finished != task)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out waiting for {what}.");
        }

        delayCancellation.Cancel();
        await task;
    }

    // ---- the calls into CEF; kept apart because an async method cannot hold a pointer ----

    private unsafe void CreateBrowser()
    {
        // Frames as textures of the GPU, where the host wants them and this system has a way to share them. Without a way CEF is not
        // told to make them; ordinary pages come to OnPaint, and pages with moving pictures are captured through DevTools.
        if (_options.SharedTextures)
        {
            _exporter = SharedTextureExporters.TryCreate(out _sharedTextureNote);
            if (_exporter is null)
            {
                WorkerLog.Information("Frames are not shared as textures: " + _sharedTextureNote);
            }
        }

        void* windowInfo = PlatformArguments.CreateOffscreenWindowInfo(_options.Width, _options.Height, _exporter is not null);
        var settings = default(cef_browser_settings_t);
        settings.size = (nuint)sizeof(cef_browser_settings_t);
        // Transparent where the page paints nothing: windowless browsers paint on a clear background when this is 0.
        settings.background_color = 0;
        settings.windowless_frame_rate = 60;
        settings.javascript_access_clipboard = 2; // STATE_DISABLED
        settings.javascript_dom_paste = 2;
        using var blank = new ScopedCefString("about:blank");

        try
        {
            _browser = CefLibrary.cef_browser_host_create_browser_sync(windowInfo, _client.Share(), blank.Pointer, &settings, null, null);
        }
        finally
        {
            NativeMemory.Free(windowInfo);
        }

        if (_browser == null)
        {
            throw new InvalidOperationException("CEF could not create a browser.");
        }

        _host = _browser->get_host(_browser);
        _registration = _host->add_dev_tools_message_observer(_host, _observer.Share());
    }

    private unsafe bool BrowserIsLoading() => _browser != null && _browser->is_loading(_browser) != 0;

    private unsafe bool BeginClose()
    {
        if (_browser == null || _host == null)
        {
            return false;
        }

        _closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host->close_browser(_host, 1);
        return true;
    }

    // The observer's registration and the host are other views of the browser, and hold references to it as well.
    private unsafe void ReleaseHostObjects()
    {
        if (_registration != null)
        {
            CefObjects.Release(_registration);
            _registration = null;
        }

        if (_host != null)
        {
            CefObjects.Release(_host);
            _host = null;
        }
    }

    private unsafe void ReleaseBrowser()
    {
        if (_browser != null)
        {
            CefObjects.Release(_browser);
            _browser = null;
        }
    }

    private unsafe void RequestFrame()
    {
        _host->send_external_begin_frame(_host);
    }

    // A frame that the browser cannot finish keeps CEF from taking another begin frame, and nothing more would happen. Hiding the browser
    // makes its compositor abort the draw that never came and activate the tree that waits for it, which ends the frame; showing it
    // again goes on from there, and the page draws everything again. The page sees its visibility change.
    private unsafe void GetGoingAgain()
    {
        _host->was_hidden(_host, 1);
        _host->was_hidden(_host, 0);
    }

    private unsafe bool SendDevToolsMessage(byte[] bytes)
    {
        if (_host == null)
        {
            return false;
        }

        fixed (byte* pointer = bytes)
        {
            return _host->send_dev_tools_message(_host, pointer, (nuint)bytes.Length) != 0;
        }
    }

    // ---- events from CEF, on the CEF thread ----

    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs run without CEF.")]
    unsafe void IPageEvents.OnPaint(int type, void* buffer, int width, int height)
    {
        _paintCount++;
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] OnPaint {width}x{height} target={(_target != 0)} waiting={(_paint is { Task.IsCompleted: false })}");
        }

        // A second callback can arrive before the continuation of the first one clears _paint.
        // Leave a completed frame alone, just as OnAcceleratedPaint does.
        if (_testDropPaints > 0 || _target == 0 || _paint is not { Task.IsCompleted: false })
        {
            return;
        }

        long bytes = (long)width * height * 4;
        if (bytes > _targetCapacity)
        {
            _paint.TrySetException(new InvalidOperationException($"The page painted {width}x{height}, which does not fit the frame."));
            return;
        }

        Buffer.MemoryCopy(buffer, (void*)_target, _targetCapacity, bytes);
        _paintedWidth = width;
        _paintedHeight = height;
        _paint.TrySetResult();
    }

    unsafe void IPageEvents.OnAcceleratedPaint(int type, void* info)
    {
        _paintCount++;
        if (s_trace)
        {
            WorkerLog.Information($"[{s_clock.Elapsed.TotalMilliseconds:0.0}] OnAcceleratedPaint target={(_target != 0)} waiting={(_paint is { Task.IsCompleted: false })}");
        }

        // The frames that come while nobody waits (the begin frames of the barrier, a repeat of the one that was taken, an extra one at the
        // start) are lent and gone: nothing to keep, and copying them would make a texture each for nothing.
        if (_testDropPaints > 0 || _target == 0 || _paint is not { Task.IsCompleted: false } || _exporter is not { } exporter)
        {
            return;
        }

        // A frame that is kept is copied here, inside the callback: the texture goes back to CEF's pool when this returns.
        if (!_requirePixels && !_sharedTexturesFailed)
        {
            if (exporter.TryExport(info, out SharedTextureFrame frame, out string? failure))
            {
                _exported = frame;
                _paintedWidth = frame.Width;
                _paintedHeight = frame.Height;
                _paint.TrySetResult();
                return;
            }

            // The page goes on with pixels: this frame is read into the target below, and so are the ones after it.
            _sharedTexturesFailed = true;
            WorkerLog.Warning("A frame could not be shared as a texture; the page's frames are read into memory instead: " + failure);
            _warnings.Add("shared textures are off for this page: " + failure);
        }

        if (exporter.TryReadPixels(info, (void*)_target, _targetCapacity, out int width, out int height, out string? reason))
        {
            // These pixels are the frame: a texture that an earlier paint of this render named is not.
            _exported = null;
            _paintedWidth = width;
            _paintedHeight = height;
            _paint.TrySetResult();
        }
        else
        {
            // Neither a texture nor pixels could be had from CEF's frame, so the next page is not opened for textures at all.
            SharedTextureExporters.MarkUnusable(reason ?? "CEF's frame could not be read.");
            _paint.TrySetException(new InvalidOperationException("The frame could not be read: " + reason));
        }
    }

    unsafe void IPageEvents.OnAfterCreated(cef_browser_t* browser) => _created?.TrySetResult();

    void IPageEvents.OnBeforeClose() => _closed?.TrySetResult();

    void IPageEvents.OnLoadingStateChange(bool isLoading)
    {
        if (!isLoading)
        {
            _load?.TrySetResult(true);
        }
    }

    void IPageEvents.OnLoadError(bool isMainFrame, int errorCode, string? errorText, string? failedUrl)
    {
        if (!isMainFrame)
        {
            // A frame of the page that was refused or did not load is the page's matter, and a warning.
            _warnings.Add($"a frame did not load: {errorText} for {failedUrl}");
            return;
        }

        // -3 is a navigation that another one replaced; anything else means the page did not arrive.
        if (errorCode != -3)
        {
            _fault = $"{errorText} ({errorCode}) for {failedUrl}";
            _load?.TrySetResult(false);
        }
    }

    void IPageEvents.OnConsoleMessage(int level, string? message, string? source, int line)
    {
        // CEF's log severities: 3 is a warning, 4 an error.
        if (level >= 4 && message is not null)
        {
            _warnings.AddConsoleError(message, source, line);
        }
    }

    void IPageEvents.OnRenderProcessTerminated(int status, int errorCode, string? errorText)
    {
        _fault = $"The page's process ended ({status}): {errorText}";
        foreach (TaskCompletionSource<JsonDocument> waiter in _pending.Values)
        {
            waiter.TrySetException(new InvalidOperationException(_fault));
        }

        _paint?.TrySetException(new InvalidOperationException(_fault));
        _load?.TrySetResult(false);
    }

    void IPageEvents.OnDevToolsMessage(ReadOnlySpan<byte> message)
    {
        if (_pending.Count == 0
            || !TryPeekResponseId(message, out int number)
            || !_pending.TryGetValue(number, out TaskCompletionSource<JsonDocument>? waiter))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message.ToArray());
        }
        catch (JsonException)
        {
            return;
        }

        waiter.TrySetResult(document);
    }

    // Skips unsolicited DevTools events without copying or parsing their JSON into a JsonDocument.
    private static bool TryPeekResponseId(ReadOnlySpan<byte> message, out int id)
    {
        id = 0;
        try
        {
            var reader = new Utf8JsonReader(message);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("id"u8))
                    {
                        return reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out id);
                    }

                    // Events carry "method" first and no "id"; bail out immediately without scanning the event payload.
                    if (reader.ValueTextEquals("method"u8))
                    {
                        return false;
                    }

                    if (!reader.TrySkip())
                    {
                        return false;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    // On the IO thread of CEF for a request, on its main thread for a navigation; the list takes its own lock.
    void IPageEvents.OnBlockedRequest(string? url) => _warnings.Add("blocked request: " + url);

    void IPageEvents.OnFileServed(string path)
    {
        // The pictures that a name makes of the files, and those whose names say nothing; a script or a font is not read for this.
        string mime = PageFiles.GetMimeType(path);
        if (_movingPicture
            || !(mime.StartsWith("image/", StringComparison.Ordinal) || mime == "application/octet-stream")
            || !MovingPicture.IsMoving(path))
        {
            return;
        }

        _movingPicture = true;
        WorkerLog.Information($"The page shows a picture that moves ({Path.GetFileName(path)}): its frames are drawn with the care that one needs (#5826).");
    }
}
