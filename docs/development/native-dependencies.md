# Forks and prebuilt native dependencies

Everything Beutl uses that is not an ordinary managed package from NuGet is listed here: what it is, where it comes from, and what would let us stop carrying it. Add a row when you add a fork or a native binary, and remove it when its exit condition is met.

## What we build or fork

| Dependency | What we carry | Where | Upstream | Exit condition |
| --- | --- | --- | --- | --- |
| libSkiaSharp | Patched build for every runtime, with binaries committed | `native/SkiaSharp`, `src/Beutl.Engine/runtimes` | [mono/SkiaSharp](https://github.com/mono/SkiaSharp), [mono/skia](https://github.com/mono/skia) | Every patch below is gone |
| libBeutlDataChannel | Our C ABI over a patched libdatachannel and Mbed TLS, with binaries committed | `native/libdatachannel` | [paullouisageneau/libdatachannel](https://github.com/paullouisageneau/libdatachannel), [Mbed-TLS/mbedtls](https://github.com/Mbed-TLS/mbedtls) | The patch and `packetizer.hpp` go as below; the C ABI in `preview.cpp` stays ours |
| Beutl.CefWorker.Helper | Our own C program that starts Chromium's sandbox (its zygote) on Linux, because the HTML worker is a .NET program that cannot be forked, with binaries committed | `native/cef-host` | None | CEF's sandbox no longer needs a process that forks, or the worker stops being a .NET program |
| Beutl.CefWorker.Host.dll | Our own C++ DLL that CEF's bootstrap loads on Windows, where Chromium's sandbox is set up by the bootstrap and not by the .NET worker: it hosts the worker's assembly and runs CEF's process entry point itself. It links nethost statically, with binaries committed | `native/cef-host` | [dotnet/runtime](https://github.com/dotnet/runtime) (nethost, from the apphost pack) | CEF's sandbox no longer needs a bootstrap that hosts the application, or the worker stops being a .NET program |
| libBeutlAVF | Our own Swift library, with binaries committed because only macOS can build it | `src/Beutl.Extensions.AVFoundation` | None | A macOS job builds it for every package, so nothing has to be committed |

### What each patch waits for

| Patch | Exit condition |
| --- | --- |
| `native/SkiaSharp/vulkan-image-layout.patch` | SkiaSharp's C API exposes a backend texture's Vulkan image layout |
| `native/SkiaSharp/surface-content-change.patch` | SkiaSharp's C API exposes `SkSurface::notifyContentWillChange` |
| `native/SkiaSharp/float-target-vertex-colors.patch` | Skia's Ganesh sends colors to a float target without rounding them to 8 bits, or Beutl renders with Graphite |
| `native/SkiaSharp/freetype-fontmgr.patch` | SkiaSharp's C API can create a FreeType font manager on Windows |
| `native/SkiaSharp/fontconfig-missing-family.patch` | Skia stops family enumeration on `FcResultNoMatch` by itself |
| `native/SkiaSharp/macos-linker-version.patch` | The pinned Skia passes its minimum macOS version in a form the Xcode linker accepts |
| `native/libdatachannel/color-space-id.patch` | Upstream takes the two-byte RTP extension ID fix |
| `native/libdatachannel/packetizer.hpp` (not a patch) | Upstream fragments VP8 and VP9 payloads |

## What others build

These are not ours to patch, so they have no exit condition: they move with their package version, and FFmpeg and CEF with what Beutl downloads for the user.

| Native code | Comes from | Upstream |
| --- | --- | --- |
| MoltenVK | `Silk.NET.MoltenVK.Native` | [KhronosGroup/MoltenVK](https://github.com/KhronosGroup/MoltenVK) |
| Vulkan loader | `Silk.NET.Vulkan.Loader.Native` | [KhronosGroup/Vulkan-Loader](https://github.com/KhronosGroup/Vulkan-Loader) |
| SwiftShader | `Silk.NET.Vulkan.SwiftShader.Native` | [google/swiftshader](https://github.com/google/swiftshader) |
| shaderc | `Silk.NET.Shaderc.Native` | [google/shaderc](https://github.com/google/shaderc) |
| OpenAL Soft | `Silk.NET.OpenAL.Soft.Native` | [kcat/openal-soft](https://github.com/kcat/openal-soft) |
| Assimp | `Ultz.Native.Assimp` | [assimp/assimp](https://github.com/assimp/assimp) |
| HarfBuzz | `HarfBuzzSharp`, `HarfBuzzSharp.NativeAssets.Linux` | [harfbuzz/harfbuzz](https://github.com/harfbuzz/harfbuzz) |
| Avalonia's platform libraries | Avalonia's packages, transitively | [AvaloniaUI/Avalonia](https://github.com/AvaloniaUI/Avalonia) |
| macOS terminal launcher | `RoyalApps.RoyalTerminal.Terminal.Pty.Unix`, via `RoyalApps.RoyalTerminal.Avalonia` | [RoyalTerminal](https://github.com/royalapplications/RoyalTerminal) |
| libnode | Not bundled: Beutl downloads the `Microsoft.JavaScript.LibNode` package for its platform from [nuget.org](https://www.nuget.org/packages/Microsoft.JavaScript.LibNode), without asking, when an agent is first used (`NodeComponent`). The publish of `Beutl.Agents.Worker`, which embeds Node.js, writes the version it references and its SHA-512 to `libnode.json`; a local build has the library beside the worker instead | [microsoft/node-api-dotnet](https://github.com/microsoft/node-api-dotnet) |
| FFmpeg | Not bundled: when Beutl starts without it, `FFmpegComponent` downloads it from [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) on Windows and Linux, checked against the SHA-256 that GitHub lists for the file, and installs it with Homebrew on macOS (where Homebrew is missing, once the user asks for it), for the GPL worker only (see the [license boundary](gpl-mit-boundary.md)) | [FFmpeg/FFmpeg](https://github.com/FFmpeg/FFmpeg) |
| CEF | Not bundled: the editor and the headless host install it, without asking, when a page first needs it (`CefComponent`), from [cef-builds.spotifycdn.com](https://cef-builds.spotifycdn.com/), checked against the SHA-1 pinned in `src/Beutl.Html/CefPin.cs`, which is the one place that names the version; for `Beutl.CefWorker` only | [chromiumembedded/cef](https://github.com/chromiumembedded/cef) |
| ONNX Runtime | Not bundled: when a background is first removed, a slow video is first interpolated with the optical flow, people are first followed, speech is first written down, or voices are first isolated, `OnnxRuntimeComponent` downloads the libraries that `OnnxRuntimeDistribution` pins, checked against their SHA-256: ONNX Runtime from its [releases](https://github.com/microsoft/onnxruntime/releases) and its WebGPU plugin from [pypi.org](https://pypi.org/project/onnxruntime-ep-webgpu/) on macOS and Linux, and version 1.24.4, the last one with DirectML, from [nuget.org](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime.DirectML) on Windows, with `DirectML.dll` from [pypi.org](https://pypi.org/project/onnxruntime-directml/) on x64. There is none for Macs with an Intel processor | [microsoft/onnxruntime](https://github.com/microsoft/onnxruntime) |
| BiRefNet lite | Not bundled: `BackgroundModelComponent` downloads the model with ONNX Runtime. We export it ourselves, see `native/matting/README.md` | [ZhengPeng7/BiRefNet](https://github.com/ZhengPeng7/BiRefNet) |
| EdgeTAM | Not bundled: `SubjectTrackerComponent` downloads the model with ONNX Runtime when subjects are first picked. We export it ourselves, see `native/matting/README.md` | [facebookresearch/EdgeTAM](https://github.com/facebookresearch/EdgeTAM) |
| RIFE | Not bundled: `RifeComponent` downloads the model with ONNX Runtime when a slow video is first interpolated with the optical flow, except on Macs where macOS does that itself. We export it ourselves, see `native/matting/README.md` | [hzwer/Practical-RIFE](https://github.com/hzwer/Practical-RIFE) |
| YOLOX-s and YuNet | Not bundled: `PersonDetectorComponent` downloads both models when a video or an image is first to follow the people in it, each from the publisher and checked against its SHA-256: who is in a picture, and where the faces are. YOLOX is Apache-2.0, and YuNet is MIT | [Megvii-BaseDetection/YOLOX](https://github.com/Megvii-BaseDetection/YOLOX), [opencv/opencv_zoo](https://github.com/opencv/opencv_zoo) |
| DPDFNet2 | Not bundled: `VoiceModelComponent` downloads the model for 48 kHz from its publisher when noise reduction first keeps only voices, checked against its SHA-256. The model is Apache-2.0 | [Ceva-IP/DPDFNet](https://huggingface.co/Ceva-IP/DPDFNet) |
| Haas-ja, japanese-hubert-base-phoneme-ctc, and the dictionary of Open JTalk | Not bundled: when a transcript in Japanese is first made, `JapaneseModelComponent` downloads them, checked against their SHA-256: what is said, where in the sound it is, and how it is read. Both models are Apache-2.0, the dictionary is BSD and keeps its `COPYING` beside it | [third-intelligence/Haas-ja-v1.5](https://huggingface.co/third-intelligence/Haas-ja-v1.5), [prj-beatrice/japanese-hubert-base-phoneme-ctc-v4](https://huggingface.co/prj-beatrice/japanese-hubert-base-phoneme-ctc-v4), [r9y9/open_jtalk](https://github.com/r9y9/open_jtalk) |
| Cohere Transcribe 2 Nano | Not bundled: when a transcript in one of the 13 other languages is first made, `MultilingualModelComponent` downloads the 4-bit export of onnx-community, checked against its SHA-256, and has it calculate with 8-bit numbers in place of floating point ones, which its two graph files say. The model is Apache-2.0 | [CohereLabs/cohere-transcribe-2.0-nano](https://huggingface.co/CohereLabs/cohere-transcribe-2.0-nano), [onnx-community/cohere-transcribe-2.0-nano-ONNX](https://huggingface.co/onnx-community/cohere-transcribe-2.0-nano-ONNX) |

Some of these packages bring files that Beutl never loads. `nukebuild/DistributionTrimmer.cs` leaves them out of what ships: SwiftShader on macOS, where only a MoltenVK device can back Skia, the newer of the two Assimp libraries, which `Silk.NET.Assimp` does not ask for, and HarfBuzz's debug symbols. It also leaves out the parts of ASP.NET Core that nothing in the output references. Look there when a package update renames or adds a library.

## How the committed binaries are checked

Each binary we commit carries a record of what built it. CI compares libSkiaSharp and libBeutlAVF with theirs.

- **libSkiaSharp:** `python3 native/SkiaSharp/verify.py` checks the source, patch and binary hashes against `build.json` in each runtime, and the architecture and exports of the binary. See `native/SkiaSharp/README.md`.
- **libBeutlDataChannel:** the source pins and SHA-256 manifests sit next to each runtime, but nothing compares them with the committed files: the native workflow builds and tests fresh ones. Review the manifest when replacing a runtime. See `native/libdatachannel/README.md`.
- **Beutl.CefWorker.Helper and Beutl.CefWorker.Host.dll:** `python3 native/cef-host/verify.py` checks the source and binary hashes against the `manifest.json` in each runtime, the architecture, that a Linux helper is executable, that a Windows DLL imports only `kernel32.dll` and `advapi32.dll` and was built against the nethost package that `native/cef-host/windows/nethost.json` pins; `native/cef-host/test_verify.py` and the verify step of `dotnet.yml` and `build-executable.yml` run it in CI. `.github/workflows/build-cef-host-native.yml` rebuilds both architectures. See `native/cef-host/README.md`.
- **libBeutlAVF:** `python3 build/avf_build_record.py` checks a hash of the Swift sources and of each dylib against `src/Beutl.Extensions.AVFoundation/runtimes/build.json`, which also names the toolchain. `build/test_avf_build_record.py` runs that check in CI, so a change to the Swift sources committed without new dylibs fails there.

To change libBeutlAVF, edit the Swift sources and run `dotnet build src/Beutl.Extensions.AVFoundation` on macOS. The Swift build overwrites both dylibs and rewrites `build.json`; commit all three with the source change.

## Signing on Windows

The HTML worker is started through CEF's bootstrap (`bootstrapc.exe`), which checks the signatures of its own file, of `chrome_elf.dll` and of `Beutl.CefWorker.Host.dll`: all three have to be unsigned, or all signed by the same signer, and it stops with an error otherwise. Beutl's Windows files are unsigned, as are the files of the CEF distribution, so the three agree. The editor downloads CEF at run time, so Beutl cannot sign the two files that come from it. If a signing step is ever added to the Windows build, leave `Beutl.CefWorker.Host.dll` out of it, or sign all three with one certificate.
