# CEF sandbox helpers

Chromium runs the processes that draw a page in a sandbox, and building it takes a program that is not .NET: on Linux the
sandbox is made by a zygote, a process that forks the ones that draw pages, and a .NET process cannot be forked. The HTML
worker (`src/Beutl.CefWorker`) is a .NET program, so a small native one starts those processes. Normal .NET builds compile no
native code: `runtimes` holds the binaries, as `native/libdatachannel` does.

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

## Building and checking

```sh
python3 native/cef-host/build.py --rid linux-x64    # on an x64 Linux machine
python3 native/cef-host/build.py --rid linux-arm64  # on an ARM64 Linux machine
python3 native/cef-host/verify.py
```

`build.py` writes `runtimes/<rid>/native/Beutl.CefWorker.Helper` and a `manifest.json` that names the SHA-256 of the binary and
of the source, the architecture and the compiler. The checked-in binaries were built on Ubuntu 22.04 (glibc 2.35, gcc 11), the
oldest runner of `.github/workflows/build-cef-host-native.yml`, which builds both architectures and says whether the runner's
binary is the checked-in one. `verify.py` runs in CI and fails when the source changed without new binaries, when a binary is not
the one its manifest names, or when it is of another architecture or not executable.

`src/Beutl.CefWorker/CefHelper.targets` copies the helper of the build's RID next to the worker (and into its publish output), and
the Nuke publish carries it with the worker.

## Moving to another CEF build

The helper calls `cef_api_hash(BEUTL_CEF_API_VERSION, 0)` before anything else, and the define in `linux/beutl-cef-helper.c` is the
`CefPin.ApiVersion` of `src/Beutl.Html/CefPin.cs`: change both, and rebuild both runtimes (`CefPinTests` compares them).
