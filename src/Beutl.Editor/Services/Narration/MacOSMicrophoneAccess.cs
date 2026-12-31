using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Beutl.Editor.Services.Narration;

// macOS asks the user before an app may listen. Without the permission a microphone gives silence, and an app whose Info.plist does
// not say what it is for is ended when it asks, as it would be in a development build.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "AVFoundation interop runs only on macOS; CI collects coverage on Linux.")]
internal static unsafe partial class MacOSMicrophoneAccess
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const nint NotAsked = 0;
    private const nint Restricted = 1;
    private const nint Denied = 2;
    private const nint Granted = 3;

    private static readonly nint s_library = NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
    // AVMediaTypeAudio.
    private static readonly nint s_audio = *(nint*)NativeLibrary.GetExport(s_library, "AVMediaTypeAudio");

    // Not beforefieldinit, so the framework is loaded only on first use, which is on macOS.
    static MacOSMicrophoneAccess()
    {
    }

    public static bool IsDenied => Status is Denied or Restricted;

    private static nint Status => Send(Class("AVCaptureDevice"), Selector("authorizationStatusForMediaType:"), s_audio);

    public static Task<bool> RequestAsync()
    {
        nint status = Status;
        // Whoever started a build without the description is who the system asks about, once the microphone is opened.
        if (status != NotAsked || !HasDescription) return Task.FromResult(status is Granted or NotAsked);

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        nint descriptor = (nint)NativeMemory.AllocZeroed((nuint)(2 * sizeof(nint)));
        ((nint*)descriptor)[1] = sizeof(Block);
        var block = new Block
        {
            Isa = NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "_NSConcreteStackBlock"),
            Invoke = (nint)(delegate* unmanaged[Cdecl]<nint, byte, void>)&OnAnswered,
            Descriptor = descriptor,
            State = GCHandle.ToIntPtr(GCHandle.Alloc(answer)),
        };
        // The system copies it, and calls it once.
        Send(Class("AVCaptureDevice"), Selector("requestAccessForMediaType:completionHandler:"), s_audio, (nint)(&block));
        return answer.Task;
    }

    private static bool HasDescription
    {
        get
        {
            nint key = SendText(Class("NSString"), Selector("stringWithUTF8String:"), "NSMicrophoneUsageDescription");
            return Send(Send(Class("NSBundle"), Selector("mainBundle"), 0), Selector("objectForInfoDictionaryKey:"), key) != 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAnswered(nint block, byte isGranted)
    {
        GCHandle handle = GCHandle.FromIntPtr(((Block*)block)->State);
        ((TaskCompletionSource<bool>)handle.Target!).TrySetResult(isGranted != 0);
        handle.Free();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public nint Isa;
        public int Flags;
        public int Reserved;
        public nint Invoke;
        public nint Descriptor;
        public nint State;
    }

    [LibraryImport(LibObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);

    [LibraryImport(LibObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint argument);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint first, nint second);

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendText(nint receiver, nint selector, string text);
}
