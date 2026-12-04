using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Services.SleepPrevention;

internal static partial class SleepInhibitor
{
    // A power request and not SetThreadExecutionState, whose state belongs to the calling thread and ends with it.
    [SupportedOSPlatform("windows")]
    internal sealed partial class WindowsPowerRequest : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const uint SimpleString = 0x1;
        private const int SystemRequired = 1;

        private WindowsPowerRequest(nint handle)
            : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        internal static unsafe WindowsPowerRequest Create(string reason)
        {
            WindowsPowerRequest request;
            fixed (char* text = reason)
            {
                var context = new ReasonContext { Flags = SimpleString, SimpleReason = text };
                request = new WindowsPowerRequest(PowerCreateRequest(&context));
            }

            if (request.IsInvalid || !PowerSetRequest(request, SystemRequired))
            {
                var error = new Win32Exception();
                request.Dispose();
                throw error;
            }

            return request;
        }

        // Closing the handle takes the request back.
        protected override bool ReleaseHandle() => CloseHandle(handle);

        // REASON_CONTEXT, with the union's larger member as padding.
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct ReasonContext
        {
            public uint Version;
            public uint Flags;
            public char* SimpleReason;
            private readonly uint _unusedId;
            private readonly uint _unusedCount;
            private readonly nint _unusedStrings;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static unsafe partial nint PowerCreateRequest(ReasonContext* context);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool PowerSetRequest(WindowsPowerRequest request, int requestType);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}
