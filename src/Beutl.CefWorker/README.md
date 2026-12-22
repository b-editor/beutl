# Beutl.CefWorker

The process that draws HTML pages with CEF (Chromium Embedded Framework), one page per request, and hands the pixels to
Beutl. It is MIT-licensed. CEF itself is not shipped. A caller installs the pinned build with `CefInstaller.InstallAsync`
before it opens a page, as `HtmlWorkerClient.OpenPageAsync` only starts the worker, and the worker does not start without it
(`HtmlRuntimeMissingException`). Both hosts do that without asking, when a page first needs it (`CefInstallService`, one download
for every page that asks): the headless host has the page wait for it, and the editor, whose preview must go on drawing, starts it
in the background, shows how far it got in the title bar's status, and has only the renders that write their output wait for it
(`IHtmlPageProvider.PrepareForOutputAsync`). `src/Beutl.Html/CefPin.cs` names the version, the downloads and their SHA-1 sums, in one place.

## Why a process of its own

Chromium is large, wants the main thread of its process, and takes a crash with it. The worker runs it off-screen
(windowless, transparent background), speaks the `Beutl.FFmpegIpc` transport and shared memory like the FFmpeg worker does,
and can be killed and started again without the editor noticing more than one failed frame.

## How a frame is drawn

A page follows the HyperFrames contract: `window.__hf.duration` and `window.__hf.seek(t)`. The worker waits until both are
there, and for each frame calls `seek(t)`, waits for what the seek leaves pending (a returned promise, fonts, images, media
that are seeking), asks Chromium for begin frames until the page has run two animation frames, and copies the next paint
into the shared-memory slot of the host. Premultiplied BGRA, sRGB; where the page draws nothing the pixels are transparent.
Variables reach the page as `window.__hfVariables`, and through `window.__hyperframes.getVariables()` over the defaults the
page declares in `data-composition-variables`. The bindings in the markup are applied as HyperFrames applies them, while the
page loads, so its scripts find them done: `data-var-text`, `data-var-src` on an image, video, audio or source element, and the
`--id` custom property of each string, number and boolean on the root element, and on a composition whose own `style` sets it.

A page reads its variables while it loads, so a frame with other values loads the page again, and a page that takes its length
from a variable has another. The length is read again at the end of every seek, in the script of the seek, and every answer to a
request that seeks the page (a frame, a question about the clips, a measure) carries it as `Duration`: the length for the variables
of that request, where the answer to the open says it for the variables the page was opened with. The host keeps it for each set
of variables, as it keeps frames, and says it again after each call.

### Some clips of a composition

A frame can be asked for some of the top-level timed clips of a composition: the elements that have an `id` and `data-start`, in
the root (the outermost `data-composition-id`, or the body), and that no other timed element or composition holds. A nested
composition is one clip, and what is inside it stays in the page. The request names the clips (`clipIds`) and whether the page
itself is drawn with them (`includePage`); the older `clipId`, one clip, is the same as a request for it alone. After the seek, a
style sheet hides what the request leaves out:

- with the page, only the clips that are not named are hidden, which leaves the page (its background and whatever is outside the
  clips) and the named clips as the browser composes them: a `mix-blend-mode` or a `backdrop-filter` of a clip sees the clips below it;
- without the page, everything that is not a named clip or inside one is hidden, the root and the body with their backgrounds
  included, and each named clip is pinned to the visibility the page gave it, so a page that hides a clip outside its window still does;
- no request for clips draws the page whole.

The style sheet is the worker's: the page's own elements are not touched, the scripts keep running (a hidden clip is still in the
page, and is seeked with it), and the style is taken away for a frame of the whole page.

The engine draws the clips of a composition that sit next to each other on the timeline in one such frame, and splits them where
a Beutl element goes between them or Beutl changes one of them alone. Where it asks for clips in one frame it first asks the page how
it paints them (`QueryHtmlPage`): the worker seeks the page, takes the browser's DOM snapshot with its paint order, and ranks the
clips that paint, from the lowest, with boxes in one stacking context in the order of the document. A clip that the page has and
that paints nothing, such as one that is hidden, is said to have 0, and one that it does not have is left out of the answer. The
engine keeps the clips of a group together only where the timeline agrees with that order, so that a layer the user moved in the
timeline is still in front, and it does not group a clip that the answer leaves out with the clips around it.
A page can stack its clips differently as it plays, so the engine asks for each time that it draws, and keeps the answer for that
time. The question costs the snapshot, which grows with the number of nodes in the page: a fraction of a millisecond more than a
render for a small page, and a few milliseconds for a thousand boxes.
A clip that the engine could not group, or one that Beutl changes alone, is drawn by itself, and what its style reads of what is behind
it is what the next section says.
A frame of some clips is handed over as the frame of the whole page is: as a texture of the GPU where the page has them
(below), and as pixels in the shared memory otherwise.

### A clip that reads what is behind it, where Beutl drew something there

The browser composes the clips of one render, so a `mix-blend-mode` or a `backdrop-filter` of a clip sees the clips below it in the
same render. It cannot see what Beutl drew under the page (an element of the timeline between two clips), so the engine says
what such a clip does to the engine's own picture of it. Where something is drawn below a clip, the question `QueryHtmlPage` carries
`includeStyles`, and each clip's answer also holds what its style does to what is behind it: the computed `mix-blend-mode` and
`backdrop-filter`, the opacity of the clip and of what holds it, its border box and the radii of its corners, whether its element is a
stacking context and a backdrop root, whether its area is not the rectangle of its box in the page's pixels (a rotation, a skew, a scale, 3D, a clip path or a mask),
and whether something inside the clip blends or filters. It is read with the order, at the time of the frame, and costs a read of the
computed style of the clips' subtrees (a fraction of a millisecond per thousand nodes).

What the engine does with it:

| What the clip reads | What the engine does |
| --- | --- |
| `mix-blend-mode` on the clip's element, of the names Beutl has a blend mode for (`multiply`, `screen`, `overlay`, `darken`, `lighten`, `color-dodge`, `color-burn`, `hard-light`, `soft-light`, `difference`, `exclusion`, `hue`, `saturation`, `color`, `luminosity`, `plus-lighter`) | The clip is a part of its own, drawn with that blend mode of Beutl's. A blend mode that the user gave the clip in Beutl is the one that is used |
| `backdrop-filter` of `blur`, `brightness`, `saturate`, `grayscale`, `hue-rotate`, `invert` and `opacity` functions, on a box that is a rectangle with round corners | Beutl filters what is behind the clip with the effects that match, inside the clip's border box and its rounded corners, at the opacity of the element, and the clip's own picture goes over it |
| What has no match: `plus-darker`, `sepia`, `contrast`, `drop-shadow`, `url()`, a filter that does not read, an element that is turned, skewed, scaled (by its transform, its `scale` property, a zoom, or what holds it), in 3D, clipped or masked, corners that are elliptical, or something inside the clip that blends or filters what is outside the clip | The last resort, below |

A part is cut where something is drawn below it and the clip reads: a clip that is blended as a whole is a part of its own; a clip with
a backdrop filter starts a part that takes the clips above it, which are drawn over its filtered backdrop; a clip that needs the last
resort takes the clips above it as well, whatever they read, since the page draws them over the same picture. A run of clips at the
bottom of the frame, with nothing under it, is not asked about styles at all.

The last resort has the page do it. The engine reads back what Beutl has drawn so far, brings it to the page's pixels, in sRGB and at the
density of the render, and puts it in the second frame of the page's shared memory (`HtmlRenderFrameRequest.BackdropSlot`, with its
size in `BackdropWidth` and `BackdropHeight`; the page's buffer holds two frames for it). The worker serves the picture to the page
under a name of the page's own origin (`/.beutl-backdrop`, which no file of the folder can take), and a script reads it into a canvas
(`#hf-backdrop`) that is the first child of the composition's root, fixed to the viewport, and the lowest layer of the stacking context
it is in. The clips' blend modes and backdrop filters see it as they see anything painted before them. The frame is taken, the canvas is
taken away, and the engine puts the frame back over the pixels the picture came from, replacing them, sample for sample. The page's file
is not touched, and the page needs no API for it: the canvas exists only while the frame is drawn. The frame holds what was under the
clips at that moment, so it is never kept, and a frame that has one is drawn again whenever it is asked for. It is the slowest way to draw a
clip: the whole surface is read back, converted, written, copied into the page and drawn again.

What stays approximate where Beutl does it: the functions of a backdrop filter run on the encoded values that a browser applies them
to (Beutl's `Gamma` of 2.2 goes before and after them, a plain power that is off the curve of sRGB by a couple of levels in the darkest
tones), so a blur, an `invert` or a `brightness` gives the page's own tones to within a few levels. Beutl composes in linear light, so
the blend modes other than `multiply` differ from the browser's, and so does a clip's own picture where it is translucent: the 15 % white
of a frosted panel is lighter over a dark color in the scene than in the page, as is any translucent clip that Beutl composes across a
split. A backdrop filter's blur reads past the border of the box, where the browser repeats the edge. A clip with both a blend mode and a
backdrop filter has its backdrop filtered and then the clip blended. The last resort brings what is under the page to 8 bits of sRGB, so a
value above 1 of an HDR scene is clamped in the page's area.

### A page that is as it was

A page that does not change from one frame to the next has no need to be drawn for each of them, and drawing it is slower than it
looks: the browser is sent begin frames at 60 per second, and a page that has nothing new to paint and is asked again within about
10 ms of its last paint takes two of them, 37 ms, however simple it is. So the worker tells, after the seek, whether the page is as it
was when it drew the frame that the host holds, and draws nothing where it is.

Every frame the worker draws has a `stamp`, and a request may carry the stamp of the frame of the same parts (`since`); the answer is
the frame, or `unchanged`, which says that the frame of `since` is the frame of this time. What is compared is the state of the page,
and a watch that the worker installs in every document before its scripts run keeps it. The state is a count that goes up whenever
anything that can change a pixel is seen to have changed since the question before:

- a write of the page's own scripts to the document (a `MutationObserver` of the whole document, with the old values, so that a write that
  puts back what was there, and a text that is replaced by an equal one, are not a change);
- a style sheet that is not what it was, or an animation that is not where it was (its phase, progress and iteration, which the seek sets);
- a script that scrolled something, a form control that holds another value, a font that was added;
- a style sheet that a script turned off or gave other media; the target and the composite mode of an animation, and the keyframes and
  timing of an animation that a script made (`element.animate()`, `new Animation()`), which a script can replace while no rule, no node
  and no progress changes. The keyframes of a CSS animation or transition are those of the style sheet, and are watched as part of it:
  an `@keyframes` rule that is edited is a change, and `setKeyframes()` on one of these animations is not seen.

The worker's own writes (the isolation style, the picture behind the clips) are left out. Whatever moves without a write, or is not seen,
makes the page one that cannot be told, and its frames carry no stamp, so they are drawn every time as they were: a canvas, a video, an
audio, a frame, a picture that can move (a GIF, APNG, WebP or AVIF, by its name or its type, in a `src`, a `srcset`, a `picture`, an SVG
`image`, or a `url()` of a style sheet, of one that it imports, or of a `style` attribute; nothing says that a file of these kinds is
still without decoding it), an animation that runs on its own, a callback of an animation frame that is pending (a loop that copies
what the seek stored, and a seek that leaves its writes to a frame: the question is asked before the next frame, which is where the page
would do it), a font or a picture that is still loading, a shadow tree, a box that is observed (`ResizeObserver`,
`IntersectionObserver`), a style sheet of more than 4000 rules, more than 64 animations that a script made. The cases the watch does not
see are a seek that defers its writes to a timer, state that is not written (focus, a selection, a popover), and `setKeyframes()` on a
CSS animation or transition. The watch cannot see these, so a page that does one of them still has its frames stamped, and may be given
the frame of an earlier time; `BEUTL_HTML_REUSE=0` in the environment of the worker (and of the engine) turns the question off for all
pages. With `BEUTL_CEF_TRACE=1` the warnings of each frame say what the watch found.

The state is of the whole page: a page where one clip moves is drawn for every part of it that the scene asks for, and a page that holds
still is drawn for none. A render over a picture of what is behind the clips is never taken for another.

### A picture that moves

A page that shows an animated GIF or WebP in an `<img>` used to stall on the first frame after it was left alone for a while (150 ms
was enough), and now and then on a frame drawn right after another: the browser did not run the next animation frame, and the frame timed
out after the frame timeout, 30 s (#5826). A picture that is hidden (`display: none`, `visibility: hidden`) or outside the viewport, a CSS
`background-image` and a still picture never did it.

The cause is in the scheduler of the page's compositor, which runs in the full-pipeline mode (`run-all-compositor-stages-before-draw`) so that
one begin frame commits, activates and draws. When the next frame of a picture is due it asks for a tree of its own, which has to be drawn
before another tree is activated, and the scheduler merges that tree with the commit that is coming, unless the last commit it saw was one
without updates. The last frame of the worker's barrier always is such a one. Then it makes the tree at once, the commit of the seek makes a
second, and the second cannot be activated before the first is drawn. In this mode the first is drawn at the end of the frame, which is held
back for as long as a tree waits: the frame never ends, CEF drops every begin frame that is sent while one is unfinished, and the page runs
no more animation frames. A picture is due after any pause, which is why the first frame after one stalled.

The worker looks after a page that shows such a picture, and only that page. It tells one when it serves the file: a page reaches nothing
but its own files and data it carries itself, so a picture that moves is one of the files, and its format says so (a GIF with a second
picture, a WebP with the animation flag of its header, a PNG with an animation control before its data, an AVIF with the brand `avis`).
A picture that a page builds as it runs, or that it carries as a `data:` URL, is not told, and its page is drawn as every other is. Every
other page is left as it was for the begin frame, the waits before the next render and the restart, because what is done for a picture
costs a page without one: with the extra begin frame and the waits below on every page, frames drawn in a row (1280x720, Apple M3)
took 50 % longer on average for a page whose seek moves a box (4.8 ms to
7.2 ms, and the 95th percentile of a frame went from 5 ms to 30 ms, for a begin frame with nothing to draw makes the next ones wait for
the browser's pacing), 2.3 times as long for a page of gradients and shadows, and 7.9 times for a page with a loop of animation frames of
its own (4.8 ms to 38 ms).

For a page that shows one, the worker does three things. After it has taken a frame it sends one more begin frame while the page has
nothing to commit, which makes the scheduler forget the commit without updates, so that the next frame merges the picture's tree with its
own commit. The begin frame goes out 4 ms after the capture (or as long as the capture took, if that was longer): the browser has not always
finished the frame that the pixels were taken from, which is so on Linux, where the compositor draws in software, and CEF drops a begin
frame that is sent before it has, so that one sent at once did nothing there (found by running the tests in a Linux container: every frame
after a pause stalled; of 1,150 frames after a pause 1 ms was not enough for 6, 2 ms for 1, and 4 ms for none). The next render does not
change the page until that frame is over (1 ms), which would give it a commit, and does not ask for its pixels until what the frame drew
has been delivered (4 ms, or twice as long as the last request for pixels took), which would be taken for them: a render that comes soon
after another waits, and one that comes later does not. A page can be closed during either wait (the worker closes a page without waiting for
the render that is under way, and a close takes the browser's host with it): the render then leaves the begin frame out, or ends without
asking for its pixels. `BEUTL_CEF_FRAME_GAP_MS` is the 4 ms, which `HtmlAnimatedPictureCefTests` use to hold a render in those waits and
close its page there. A render over a picture of what is behind the clips takes the picture away after that frame, for the same reason.
A page that has a loop of animation frames of its own gets nothing from the begin frame, since each of its begin frames carries a commit
that may have no updates. So a barrier that has not ended after 250 ms hides the browser and shows it again,
which makes the compositor abort the draw that never came and activate the tree that waits; the barrier is then run again. It does so only
where the page's main thread answers a call within 20 ms (an answer that came later does not count, even if the worker, kept from
the processor, found it there when it woke up): a page that is running a script of its own that takes long has a slow frame and
is not stuck, and starting its frame again would not help it, while a frame that is stuck on the compositor has nothing to run in the
page. That happens once for a barrier, and the time the barrier then takes is remembered (a slow page is given four times as long from then
on). The page sees its visibility change. `BEUTL_CEF_STUCK_MS` is the 250 ms, and 0 turns that off, which `HtmlAnimatedPictureCefTests` use
to tell the two apart.

The request for the pixels (`Invalidate`) is another care that every page gets. The capture of the browser's frames can drop a request
that comes soon after another capture, and then sends nothing until a begin frame has drawn something, which made one frame in thirty wait
a quarter of a second for a page with a picture that moves (and one in a hundred for a page with a loop of animation frames of its own).
The wait for a capture now starts at 25 ms for every page that refreshes its frame and doubles up to 250 ms. A capture that is slow and not dropped can answer
after the wait has run out and before the worker retries; that frame is taken as the one that was asked for instead of asking again,
which would copy two frames for one render into textures (a test of the shared textures counts the copies, and failed now and then on
Windows). A capture that is still on its way when the next request is made comes back as the frame before (about once in three thousand
frames drawn in a row, before the render waited for it), which is what the 4 ms are for. `BEUTL_CEF_TEST_DROP_REFRESHES=<n>` makes the
worker ignore the frames that answer the first n requests of each render, which `HtmlRefreshBackoffCefTests` use to tell the waits apart.

### Several renders at once

The worker takes the requests of different pages side by side, and a page is one tab: two renders of one page wait for each other. A
scene frame that asks for several renders (the groups that a Beutl element between two clips makes, each clip that a Beutl change draws
alone) has them started together, and the engine opens a page a second time, in a lane of its own, when two renders of it are asked
for at once, as many as `BEUTL_HTML_LANES` says (2 where the machine has the processors for it; `BEUTL_HTML_PARALLEL=0` is one, and
nothing started together). The second tab is opened in the background and the frames that are asked for before it is open are drawn by
the first, so that no frame waits for a browser to start. A lane is a browser tab that holds the memory of the page, so it is closed
after 30 seconds without a frame (a timer closes it, so it is closed also where no frame is asked for any more), and no more than three of
them are open in all, whatever pages they are of, besides the first tab of each page. The frames of the lanes are the same frames: a frame is kept by what it draws and when, and not by the tab that drew it. A part that is drawn over a picture of what
is behind it is drawn when that picture is known, by the first tab. On Windows a texture of the GPU is opened by the render thread
only, so the frames of the other lanes come as pixels.

## Frames as textures of the GPU

Reading every frame back into memory (`OnPaint`) and uploading it again costs time, most where the GPU and the CPU do not share memory.
Where CEF draws on the GPU and the system gives the worker a way to share a texture, the host can ask for the frames as textures
(`HtmlPageOptions.SharedTextures`; `CefHtmlPageProvider` asks, unless `BEUTL_HTML_SHARED_TEXTURE=0`), and the worker turns on CEF's
`shared_texture_enabled` for the page. CEF then calls `OnAcceleratedPaint` with a texture that it lends for the length of the callback,
and draws into it again afterwards, so the worker copies it, on the GPU, inside the callback, into a texture of its own that the host
opens, and answers with its handle instead of writing the pixels to the shared memory.

| System | What happens | Why |
| --- | --- | --- |
| macOS | Textures. An IOSurface per frame, copied by a blit on a Metal queue, named by its id; the renderer samples it as a Metal texture of the device Skia renders on | `OnAcceleratedPaint` delivers BGRA IOSurfaces with the sandbox on, and the pixels equal those of `OnPaint` |
| Windows | Textures. A D3D11 texture per frame, copied by the GPU on a device of the worker's, shared by an NT handle that the worker duplicates into the host process; the renderer opens it as a Vulkan image (`VK_KHR_external_memory_win32`) of the device Skia renders on | `OnAcceleratedPaint` delivers NT handles of D3D11 textures. Where the renderer's device is on another adapter than CEF's, or cannot import the handle type, the open fails and the page falls back to memory |
| Linux | Memory | The worker starts CEF with a software compositor (`disable-gpu`, `ozone-platform=headless`), and CEF then calls `OnPaint` even with `shared_texture_enabled` on |

The memory path is the fallback everywhere. A page is opened in memory when the system has no way to share a texture or the host
did not ask. When making a texture fails in the worker (`BEUTL_CEF_TEST_SHARED_TEXTURE_FAILURE=export` makes it), that frame and the
ones after it are read into the shared memory, and the answer says so. When the host cannot open a texture it was told about (`unopenable`
makes that), it asks again for the same frame as pixels and asks for pixels from then on. Only a frame that a request waits for is
copied: the begin frames that run before it draw frames that are replaced, and they are lent and gone.
`BEUTL_CEF_TEST_SHARED_TEXTURE_LOG=<file>` makes the worker note each frame it is asked to copy or to read in that file, one line each,
for the tests that count them.

On Windows a handle is the host's alone: the worker duplicates it into the host process, which owns it and closes it with the frame.

On macOS the surfaces are global, which is how a process that was not started through a Mach port opens one by its id. A global
surface can be looked up by any process of the same user that guesses its id, for as long as anything holds a reference to it: the
worker, the host while the frame is in its cache, and any process that opened it and kept it. The worker keeps a surface only until
the host asks for the next frame (by then the host has opened it and holds a reference of its own), which ends the worker's hold and
no one else's: the surface lives until the host's frame leaves its cache. `BEUTL_HTML_SHARED_TEXTURE=0` keeps every frame off the GPU
path.

## What a page can reach

Only its own folder, served from an origin of its own (`https://hc-<id>.invalid/`, a new id for every page, so that pages share no storage, cookies or service workers). Everything else is refused in layers, so that one that fails
does not open the network: a filter on every request and navigation (`RequestPolicy`), a content security policy on every
response, host names that resolve to nothing, a proxy that nothing listens on, no peer connections, no popups, dialogs,
permissions, downloads or context menus, and, where the operating system lets the worker use it, Chromium's sandbox.

- macOS: the sandbox is on. Chromium lets its processes read only the folder of the main bundle, so the host starts the worker
  through a link inside the CEF folder (`Beutl.CefWorker.<hash>`, one per deployed worker), and that folder holds CEF's
  framework and the helper apps it needs.
- Windows: on, where the worker is started through CEF's bootstrap. Since M138 the sandbox is set up by `bootstrapc.exe`, which
  CEF ships in its `Release` folder: it loads a client DLL and calls it with the sandbox info, and a managed program cannot link
  the sandbox library itself. `Beutl.CefWorker.Host.dll` (`native/cef-host`) is that DLL. In the browser process it starts this
  assembly inside the bootstrap's process, as the application host does (`hostfxr_main_startupinfo`, found with nethost, so a
  self-contained and a framework-dependent worker both work), and hands over the sandbox info in `BEUTL_SANDBOX_INFO`, which the
  worker passes to `cef_initialize`. In every process CEF starts for a page it runs CEF's process entry point itself, so no .NET
  runtime starts there. Renderers get a restricted token of the Untrusted integrity level in a job, the GPU process a Low one.
  `HtmlWorkerProcess` starts the worker through a copy of the bootstrap that it makes in CEF's `Release` folder, because the
  bootstrap needs `chrome_elf.dll` next to it and loads the DLL of its own name (`BeutlCefHost-<hash>.exe` and `.dll`, the hash
  of the DLL; no dot, which the bootstrap cuts the name at). Where that start does not work, the worker is started from its own
  executable without the sandbox, as before, and not through the bootstrap again by that host process. The bootstrap wants the
  signatures of its executable, `chrome_elf.dll` and the DLL to agree: they are all unsigned (`docs/development/native-dependencies.md`).
- Linux: on where the system lets a program without privileges make user namespaces. Chromium builds its sandbox in a zygote
  process that forks, and a .NET process cannot be forked, so a native helper (`Beutl.CefWorker.Helper`, `native/cef-host`) is the
  program CEF starts for the zygote and for every other process of a page: no .NET runtime runs in them. The worker asks the helper
  first (`--probe-userns`); where the system refuses (Ubuntu 24.04 and later, a container with Docker's default seccomp profile,
  Flatpak), and for the root user, whose sandbox Chromium refuses to start, it starts every process of CEF from its own executable
  with `no-zygote` and the sandbox off, as before, and the worker's log and `QueryHtmlWorker` say why. The Flatpak build runs
  without the sandbox. Either way there is no display server to depend on (`ozone-platform=headless`).

## The CEF folder

`CefInstaller` puts the build into `<Beutl home>/cef/<version>-<platform>/` (the archive's license and credits are kept beside it;
the platform is in the name because one home can serve builds for both processors).
On macOS that is `cefclient.app`, whose helper apps CEF starts for its renderer and GPU processes. On Windows and Linux it is
`Release/`, with the files of the archive's `Resources/` folder moved in: CEF looks for its ICU data and pak files beside its
library whatever `resources_dir_path` says. The processes CEF starts there are this executable again (`--type=...`), and
learn the folder from `--beutl-cef-dir=`, which the browser process adds to their command lines; the environment cannot carry
it, as a .NET program on Unix has no way to change the one it starts children with.

## Layout

| Path | What it is |
| --- | --- |
| `Program.cs`, `WorkerHost.cs` | The browser process and the other roles of the same executable; the IPC handlers |
| `Hosting/CefHost.cs` | CEF's settings, command line and the sandbox decision |
| `Hosting/LinuxSandbox.cs`, `Hosting/WindowsSandbox.cs`, `native/cef-host` | The helper that starts the sandbox's zygote on Linux and the DLL that CEF's bootstrap loads on Windows, and the decision to use them |
| `Hosting/CefMainThread.cs` | The main thread, CEF's external message pump, and a `SynchronizationContext` for it |
| `Hosting/PageSession.cs` | One page: open, wait for the contract, seek, paint barrier, variables |
| `Hosting/PageHandlers.cs`, `PageFiles.cs` | The handlers CEF calls for a page, the request policy, and the page's files |
| `Hosting/SharedTextureExporter.cs`, `MacSharedTextureExporter.cs` | Copying a frame that CEF lends as a texture into one the host can open |
| `Interop/` | A small binding of the CEF C API; `CefStructs.g.cs` is generated, see below |

CEF's C API is called directly (no CefGlue): the worker needs a dozen interfaces, and the binding is pinned to the headers of the
build it downloads. `cef_accelerated_paint_info_t` differs by system and is declared by hand in `Interop/PlatformStructs.cs`.

## Moving to another CEF build

1. Copy the build's version, download sizes and SHA-1 sums from <https://cef-builds.spotifycdn.com/index.json> into
   `src/Beutl.Html/CefPin.cs`, and the API hashes from the build's `include/cef_api_versions.h`.
2. Regenerate the structs: `build/cef_interop/regenerate.sh <folder with include/capi of that build>`. Read the diff; a field
   that moved is a change of the C API.
3. Run `BEUTL_CEF_DIR=<that build> dotnet test tests/Beutl.Html.Tests`.

## Trying it by hand

`Beutl.CefWorker --self-test <page folder> --cef-dir <CEF folder>` opens the page, draws frames and writes PNGs. `BEUTL_CEF_SELFTEST`
takes `w=;h=;scale=;times=;out=`. Environment variables for diagnosis:

| Variable | Effect |
| --- | --- |
| `BEUTL_CEF_DIR` | Use this CEF folder instead of the installed one |
| `BEUTL_CEF_LOG` | Write Chromium's log to this file |
| `BEUTL_CEF_TRACE=1` | Log the timing of each step of a frame |
| `BEUTL_CEF_SANDBOX=0` | Turn the sandbox off on macOS, Linux and Windows |
| `BEUTL_HTML_SHARED_TEXTURE=0` | Read every frame into memory (read by the host, `CefHtmlPageProvider`) |
