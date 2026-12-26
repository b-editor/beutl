using System.Buffers;
using System.Runtime.InteropServices;
using Vortice.Multimedia;
using Vortice.XAudio2;

namespace Beutl.Audio.Platforms.XAudio2;

public sealed unsafe class XAudioBuffer : IDisposable
{
    private void* _stream;
    private readonly object _lifetimeGate = new();
    private int _isDisposed;

    public XAudioBuffer()
    {
        Buffer = new Vortice.XAudio2.AudioBuffer();
    }

    public Vortice.XAudio2.AudioBuffer Buffer { get; }

    public int SizeInBytes { get; private set; }

    public WaveFormat? Format { get; private set; }

    public void BufferData(AudioBuffer audio)
    {
        // The format says stereo, so any other count would send too few samples or a rented array's old contents.
        if (audio.ChannelCount != 2)
            throw new ArgumentException("A buffer without a layout must be stereo.", nameof(audio));

        BufferData(audio, new WaveFormat(audio.SampleRate, 32, 2));
    }

    public void BufferData(AudioBuffer audio, AudioChannelLayout layout)
    {
        if (audio.ChannelCount != layout.ChannelCount)
            throw new ArgumentException("The layout must match the buffer's channel count.", nameof(layout));

        BufferData(
            audio,
            new WaveFormatExtensible(audio.SampleRate, 32, layout.ChannelCount) { ChannelMask = (int)layout.Speakers }
        );
    }

    private void BufferData(AudioBuffer audio, WaveFormat format)
    {
        int length = checked(audio.SampleCount * format.Channels);
        float[] interleaved = ArrayPool<float>.Shared.Rent(length);
        try
        {
            AudioConversion.Interleave(audio, interleaved);
            BufferData(interleaved.AsSpan(0, length), format);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(interleaved);
        }
    }

    public unsafe void BufferData<T>(Span<T> buffer, WaveFormat format)
        where T : unmanaged
    {
        int sizeInBytes = sizeof(T) * buffer.Length;

        fixed (T* ptr = buffer)
        {
            BufferData((IntPtr)ptr, sizeInBytes, format);
        }
    }

    public unsafe void BufferData(IntPtr buffer, int sizeInBytes, WaveFormat format)
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);

            if (_stream != null)
            {
                NativeMemory.Free(_stream);
                _stream = null;
            }

            _stream = NativeMemory.AllocZeroed((nuint)sizeInBytes);
            System.Buffer.MemoryCopy((void*)buffer, _stream, sizeInBytes, sizeInBytes);

            Format = format;
            SizeInBytes = sizeInBytes;
            Buffer.AudioDataPointer = (nint)_stream;
            Buffer.AudioBytes = (uint)SizeInBytes;
        }
    }

    public void Dispose()
    {
        lock (_lifetimeGate)
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
                return;

            Buffer.Dispose();
            if (_stream != null)
            {
                NativeMemory.Free(_stream);
                _stream = null;
            }

            Buffer.AudioDataPointer = IntPtr.Zero;
            Buffer.AudioBytes = 0;
            SizeInBytes = 0;
            Format = null;
        }
    }
}
