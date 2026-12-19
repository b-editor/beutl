# Beutl.CefWorker

The process that draws HTML pages with CEF (Chromium Embedded Framework), one page per request, and hands the pixels to
Beutl. It is MIT-licensed. CEF itself is not shipped. A caller installs the pinned build with `CefInstaller.InstallAsync`
before it opens a page, as `HtmlWorkerClient.OpenPageAsync` only starts the worker, and the worker does not start without it
(`HtmlRuntimeMissingException`). The editor does that when a person agrees to it, and the headless host on the first render
of an HTML clip. `src/Beutl.Html/CefPin.cs` names the version, the downloads and their SHA-1 sums, in one place.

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
page declares in `data-composition-variables`.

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
A clip that is drawn alone, or one that the engine could not group, does not blend with the others (`mix-blend-mode` and
`backdrop-filter` see nothing behind it), which is left to the timeline that composes the pictures.
A frame of some clips is handed over as the frame of the whole page is: as a texture of the GPU where the page has them
(below), and as pixels in the shared memory otherwise.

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
- Windows: CEF's sandbox needs the executable to link its sandbox library, which a managed program cannot, so it is off.
- Linux: off. Chromium builds its sandbox in a zygote process that forks, and a .NET process cannot be forked, so the worker
  starts every process of CEF from its executable (`no-zygote`) and has no display server to depend on
  (`ozone-platform=headless`).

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
| `BEUTL_CEF_SANDBOX=0` | Turn the sandbox off on macOS |
| `BEUTL_HTML_SHARED_TEXTURE=0` | Read every frame into memory (read by the host, `CefHtmlPageProvider`) |
