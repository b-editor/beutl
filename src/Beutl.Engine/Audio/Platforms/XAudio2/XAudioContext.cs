using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Multimedia;
using Vortice.XAudio2;

namespace Beutl.Audio.Platforms.XAudio2;

public sealed partial class XAudioContext : IDisposable
{
    private const uint RPC_E_CHANGED_MODE = 0x80010106;
    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private bool _isDisposed;

    [LibraryImport("ole32.dll", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static partial uint CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    static XAudioContext()
    {
        uint hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
        if (hr == RPC_E_CHANGED_MODE)
        {
            _ = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        }
    }

    public XAudioContext()
        : this(useDeviceDefaults: false) { }

    public XAudioContext(bool useDeviceDefaults)
    {
        try
        {
            Device = Vortice.XAudio2.XAudio2.XAudio2Create();
            if (useDeviceDefaults)
            {
                MasteringVoice = Device.CreateMasteringVoice(category: AudioStreamCategory.Other);
                var speakers = (AudioSpeakers)MasteringVoice.ChannelMask;
                DeviceLayout =
                    speakers == AudioSpeakers.None
                        ? default
                        : new AudioChannelLayout(BitOperations.PopCount((uint)speakers), speakers);
            }
            else
            {
                MasteringVoice = Device.CreateMasteringVoice(2, 44100, AudioStreamCategory.Other);
                DeviceLayout = AudioChannelLayout.Stereo;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    ~XAudioContext()
    {
        Dispose();
    }

    public IXAudio2 Device { get; }

    public IXAudio2MasteringVoice MasteringVoice { get; }

    public AudioChannelLayout DeviceLayout { get; }

    public void Dispose()
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            try
            {
                MasteringVoice?.Dispose();
            }
            finally
            {
                Device?.Dispose();
                GC.SuppressFinalize(this);
            }
        }
    }
}
