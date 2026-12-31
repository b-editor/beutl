using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Silk.NET.OpenAL;

namespace Beutl.Editor.Services.Narration;

// Listens through OpenAL Soft, which Beutl has on every system: Core Audio, WASAPI, and PulseAudio or PipeWire lie behind it.
[ExcludeFromCodeCoverage(Justification = "Needs a microphone.")]
internal sealed unsafe class OpenALMicrophones : IMicrophones
{
    private const int CaptureDeviceSpecifier = 0x310;
    private const int CaptureDefaultDeviceSpecifier = 0x311;
    private const int CaptureSamples = 0x312;
    // Of the extension ALC_EXT_disconnect.
    private const int Connected = 0x313;
    // Of the extension AL_EXT_float32.
    private const int MonoFloat = 0x10010;
    private const int Rate = 48_000;
    // How much the device keeps for a reader that is late.
    private const int BufferSeconds = 2;
    // On Windows the library puts itself before the name of each device.
    private const string Prefix = "OpenAL Soft on ";

    private readonly ILogger _logger = Log.CreateLogger<OpenALMicrophones>();
    // Loaded with the first question, as most sessions never ask one.
    private readonly Lazy<Functions> _functions = new(static () => new Functions(ALContext.GetApi(soft: true)));

    public bool IsAccessDenied => OperatingSystem.IsMacOS() ? MacOSMicrophoneAccess.IsDenied
        : OperatingSystem.IsWindows() && WindowsMicrophoneAccess.IsDenied;

    public Task<bool> RequestAccessAsync()
        => OperatingSystem.IsMacOS() ? MacOSMicrophoneAccess.RequestAsync() : Task.FromResult(!IsAccessDenied);

    public void OpenAccessSettings()
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true })?.Dispose();
        }
        else if (OperatingSystem.IsMacOS())
        {
            var open = new ProcessStartInfo("open") { UseShellExecute = false };
            open.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone");
            Process.Start(open)?.Dispose();
        }
    }

    public IReadOnlyList<string> GetNames()
    {
        try
        {
            Functions alc = _functions.Value;
            string? standard = Marshal.PtrToStringUTF8((nint)alc.GetString(0, CaptureDefaultDeviceSpecifier));
            return [.. ReadDevices(alc).Distinct().OrderByDescending(name => name == standard).Select(GetName)];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The microphones could not be listed.");
            return [];
        }
    }

    // One after another, each ended by a zero, and one more zero at the end.
    private static List<string> ReadDevices(Functions alc)
    {
        var devices = new List<string>();
        for (byte* name = alc.GetString(0, CaptureDeviceSpecifier); name != null && *name != 0;)
        {
            ReadOnlySpan<byte> text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name);
            devices.Add(Encoding.UTF8.GetString(text));
            name += text.Length + 1;
        }

        return devices;
    }

    private static string GetName(string device) => device.StartsWith(Prefix, StringComparison.Ordinal) ? device[Prefix.Length..] : device;

    public IMicrophoneInput? Open(string? name)
    {
        try
        {
            Functions alc = _functions.Value;
            nint device = 0;
            if (ReadDevices(alc).Find(item => GetName(item) == name) is { } specifier)
            {
                fixed (byte* text = Encoding.UTF8.GetBytes(specifier + '\0'))
                    device = alc.Open(text, Rate, MonoFloat, Rate * BufferSeconds);
            }

            if (device == 0) device = alc.Open(null, Rate, MonoFloat, Rate * BufferSeconds);
            if (device == 0)
            {
                _logger.LogWarning("The microphone {Name} could not be opened.", name);
                return null;
            }

            alc.Start(device);
            return new Input(alc, device);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The microphone {Name} could not be opened.", name);
            return null;
        }
    }

    private sealed class Functions(ALContext alc)
    {
        public readonly delegate* unmanaged[Cdecl]<nint, int, byte*> GetString = (delegate* unmanaged[Cdecl]<nint, int, byte*>)Find(alc, "alcGetString");
        public readonly delegate* unmanaged[Cdecl]<nint, int, int, int*, void> GetIntegers = (delegate* unmanaged[Cdecl]<nint, int, int, int*, void>)Find(alc, "alcGetIntegerv");
        public readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, nint> Open = (delegate* unmanaged[Cdecl]<byte*, int, int, int, nint>)Find(alc, "alcCaptureOpenDevice");
        public readonly delegate* unmanaged[Cdecl]<nint, byte> Close = (delegate* unmanaged[Cdecl]<nint, byte>)Find(alc, "alcCaptureCloseDevice");
        public readonly delegate* unmanaged[Cdecl]<nint, void> Start = (delegate* unmanaged[Cdecl]<nint, void>)Find(alc, "alcCaptureStart");
        public readonly delegate* unmanaged[Cdecl]<nint, void> Stop = (delegate* unmanaged[Cdecl]<nint, void>)Find(alc, "alcCaptureStop");
        public readonly delegate* unmanaged[Cdecl]<nint, void*, int, void> Read = (delegate* unmanaged[Cdecl]<nint, void*, int, void>)Find(alc, "alcCaptureSamples");

        private static nint Find(ALContext alc, string name) => alc.Context.GetProcAddress(name);
    }

    private sealed class Input(Functions alc, nint device) : IMicrophoneInput
    {
        private bool _isClosed;

        public int SampleRate => Rate;

        public bool IsConnected
        {
            get
            {
                if (_isClosed) return false;

                // Stays as it is where the library does not know.
                int isConnected = 1;
                alc.GetIntegers(device, Connected, 1, &isConnected);
                return isConnected != 0;
            }
        }

        public int Read(Span<float> samples)
        {
            if (_isClosed) return 0;

            int count = 0;
            alc.GetIntegers(device, CaptureSamples, 1, &count);
            count = Math.Min(count, samples.Length);
            if (count <= 0) return 0;

            fixed (float* to = samples) alc.Read(device, to, count);
            return count;
        }

        public void Dispose()
        {
            if (_isClosed) return;

            _isClosed = true;
            alc.Stop(device);
            alc.Close(device);
        }
    }
}
