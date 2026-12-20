# CEF sandbox helpers

Chromium runs the processes that draw a page in a sandbox, and building it takes a program that is not .NET: on Linux the
sandbox is made by a zygote, a process that forks the ones that draw pages, and a .NET process cannot be forked; on Windows it
is set up by the executable that hosts CEF, which has to link a library that only CEF's own toolchain builds (CEF ships the
executable ready-made, as a bootstrap that loads a DLL of the application). The HTML worker (`src/Beutl.CefWorker`) is a .NET
program, so a small native one does it. Normal .NET builds compile no native code: `runtimes` holds the binaries, as
`native/libdatachannel` does.

## Linux: `Beutl.CefWorker.Helper`

`linux/beutl-cef-helper.c` is the program CEF starts for its zygote and for every other child process (the worker names it as
`browser_subprocess_path`, and CEF makes it `CHILD_PROCESS_EXE`). It loads `libcef.so` from the CEF folder, which the worker
adds to each process's command line as `--beutl-cef-dir=`, selects the API version of the library and runs
`cef_execute_process`. No .NET runtime starts in a page's process.

`Beutl.CefWorker.Helper --probe-userns` answers whether the sandbox can be built here: it tries to make a user namespace and,
inside it, mount, pid and network namespaces, as the zygote does. The worker asks before it starts CEF. Where the system says no
(an unprivileged user may not create user namespaces on Ubuntu 24.04 and later, in a container with Docker's default seccomp
profile, in Flatpak's sandbox), and for the root user, which Chromium refuses to start a sandbox for ("Running as root without
--no-sandbox is not supported"), the pages are drawn without the sandbox, as they were before the helper, and
`HtmlWorkerInfoResponse.SandboxNote` and the worker's log say why. `BEUTL_CEF_SANDBOX=0` turns the sandbox off.

The Flatpak build therefore runs without Chromium's sandbox: Flatpak does not let an app make user namespaces.

## Windows: `Beutl.CefWorker.Host.dll`

`windows/beutl-cef-host.cpp` is the DLL that `bootstrapc.exe` of the CEF distribution loads and calls (`RunConsoleMain`, with
the sandbox info that every process of CEF has to pass to CEF). The bootstrap finds the DLL by its own name: the host copies
`bootstrapc.exe` and the DLL to `Release\BeutlCefHost-<hash>.exe` and `.dll` (`HtmlWorkerProcess.TryDeployBootstrap`; `Release`
because the bootstrap needs `chrome_elf.dll` next to it, and no dot in the name because the bootstrap cuts it there).

- **The browser process** is started with `--beutl-worker=<Beutl.CefWorker.dll>`. The DLL finds hostfxr as an application host
  does, with nethost (the worker's own folder first, so a self-contained worker works; then `DOTNET_ROOT`; then the registered
  location), and runs `hostfxr_main_startupinfo` for the worker's assembly in this process, where the sandbox's broker has to be.
  The sandbox info goes to the managed side in the environment variable `BEUTL_SANDBOX_INFO` (read once and removed), and
  `CefHost` gives it to `cef_initialize`. It reads the command line as UTF-16, so a path with characters outside the ANSI code
  page arrives whole.
- **Every other process** (`--type=renderer`, `gpu-process`, `utility`) loads `libcef.dll` from the folder in `--beutl-cef-dir=`,
  which the browser process adds to each command line, selects the API version and runs `cef_execute_process` with the sandbox
  info. No .NET runtime starts in them, and the DLL imports nothing but `kernel32.dll` and `advapi32.dll`, which `verify.py`
  checks.

A worker that was not started through the bootstrap has no sandbox info and runs without the sandbox, as does one started with
`BEUTL_CEF_SANDBOX=0`. When the start through the bootstrap does not work (no `bootstrapc.exe`, a DLL the system will not load,
a hostfxr that is not found: the DLL says what in its exit code and on standard error), the host starts the worker from its own
executable without the sandbox, as before there was one, and does not try the bootstrap again in that process.

**Signing.** The bootstrap checks the signatures of its executable, of `chrome_elf.dll` and of this DLL and stops unless all
three are unsigned or all are signed by the same signer. They are all unsigned. The editor downloads CEF at run time, so Beutl
cannot sign the two files that come from it: keep this DLL, and the copies of it, out of any signing step.

## Building and checking

```sh
python3 native/cef-host/build.py --rid linux-x64    # on an x64 Linux machine
python3 native/cef-host/build.py --rid linux-arm64  # on an ARM64 Linux machine
python3 native/cef-host/build.py --rid win-x64      # in a Visual Studio developer shell for x64
python3 native/cef-host/build.py --rid win-arm64    # in a developer shell for arm64 (it cross-compiles from an x64 host)
python3 native/cef-host/verify.py
```

`build.py` writes `runtimes/<rid>/native/<file>` (`Beutl.CefWorker.Helper`, `Beutl.CefWorker.Host.dll`) and a `manifest.json` that
names the SHA-256 of the binary and of the source, the architecture and the compiler (and, for the DLL, the nethost package).
The checked-in binaries were built by `.github/workflows/build-cef-host-native.yml`, which builds all four on the runners
(Ubuntu 22.04, the oldest runner of each Linux architecture, and `windows-latest`) and says whether the runner's binary is the
checked-in one. `verify.py` runs in CI and fails when the source changed without new binaries, when a binary is not the one its
manifest names, when it is of another architecture, when a helper is not executable, or when a DLL imports more than it may.

The Windows DLL links nethost statically, from the apphost pack of NuGet: `windows/nethost.json` pins the version and the hash of
the package of each RID, and `build.py` downloads it once into `.nethost/` (git ignores it). nethost is dotnet/runtime's, under the
MIT license, which `THIRD_PARTY_NOTICES.md` carries with the .NET Runtime. The build is reproducible: with the same compiler the
same file comes out (`/Brepro`, no debug information, no build path in it).

`src/Beutl.CefWorker/CefHelper.targets` copies the helper of the build's RID next to the worker (and into its publish output), and
the Nuke publish carries it with the worker.

## Moving to another CEF build

The helper calls `cef_api_hash(BEUTL_CEF_API_VERSION, 0)` before anything else, and the define in `linux/beutl-cef-helper.c` is the
`CefPin.ApiVersion` of `src/Beutl.Html/CefPin.cs`: change both, and rebuild both runtimes (`CefPinTests` compares them).
