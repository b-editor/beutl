using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Beutl.Services.SleepPrevention;

internal static partial class SleepInhibitor
{
    [SupportedOSPlatform("macos")]
    internal sealed partial class MacOSPowerAssertion : IDisposable
    {
        private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const uint Utf8 = 0x08000100;
        private const uint LevelOn = 255;

        private readonly uint _id;
        private int _isReleased;

        private MacOSPowerAssertion(uint id)
        {
            _id = id;
        }

        internal static MacOSPowerAssertion Create(string reason)
        {
            nint type = 0,
                name = 0;
            try
            {
                type = CreateString("PreventUserIdleSystemSleep");
                name = CreateString(reason);
                int result = IOPMAssertionCreateWithName(type, LevelOn, name, out uint id);
                return result == 0
                    ? new MacOSPowerAssertion(id)
                    : throw new InvalidOperationException($"IOPMAssertionCreateWithName failed with 0x{result:X8}.");
            }
            finally
            {
                if (name != 0)
                    CFRelease(name);
                if (type != 0)
                    CFRelease(type);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isReleased, 1) == 0)
                _ = IOPMAssertionRelease(_id);
        }

        private static nint CreateString(string value) =>
            CFStringCreateWithCString(0, value, Utf8) is var text and not 0
                ? text
                : throw new InvalidOperationException("CFStringCreateWithCString failed.");

        [LibraryImport(IOKit)]
        private static partial int IOPMAssertionCreateWithName(nint type, uint level, nint name, out uint id);

        [LibraryImport(IOKit)]
        private static partial int IOPMAssertionRelease(uint id);

        [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint CFStringCreateWithCString(nint allocator, string value, uint encoding);

        [LibraryImport(CoreFoundation)]
        private static partial void CFRelease(nint value);
    }
}
