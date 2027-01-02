// https://github.com/amate/MFVideoReader

using System.IO;

using Vortice.MediaFoundation;

#if MF_BUILD_IN
namespace Beutl.Embedding.MediaFoundation.Decoding;
#else
namespace Beutl.Extensions.MediaFoundation.Decoding;
#endif

public class SampleUtilities
{
    internal delegate void Lock2DAction(out nint scan0, out int pitch);

    internal delegate void Lock2DSizeAction(out nint scan0, out int pitch, out nint bufferStart, out int bufferLength);

    internal delegate void LockLinearAction(out nint data, out int maxLength, out int currentLength);

    /// <summary>
    /// Copies the sample into <paramref name="buf"/> as tightly packed rows of <paramref name="rowBytes"/> bytes.
    /// </summary>
    /// <param name="pSample">The decoded sample.</param>
    /// <param name="buf">The destination buffer.</param>
    /// <param name="copyBufferSize">The number of bytes to write to <paramref name="buf"/>; a whole number of rows.</param>
    /// <param name="rowBytes">
    /// Bytes of one tightly packed row in <paramref name="buf"/>, which the caller passes (0 copies one block). The
    /// decoder's pitch can be wider, so the rows are copied one by one through <see cref="IMF2DBuffer"/>; a sample
    /// without one is copied as one block.
    /// </param>
    public static unsafe int SampleCopyToBuffer(IMFSample pSample, nint buf, int copyBufferSize, int rowBytes)
    {
        ArgumentNullException.ThrowIfNull(pSample);
        ValidateCopyArguments(buf, copyBufferSize, rowBytes);
        if (copyBufferSize == 0)
            return 0;

        using IMFMediaBuffer spBuffer = pSample.ConvertToContiguousBuffer();
        if (rowBytes > 0)
        {
            using IMF2DBuffer2? buffer2D2 = spBuffer.QueryInterfaceOrNull<IMF2DBuffer2>();
            if (buffer2D2 != null)
            {
                int contiguousLength = buffer2D2.ContiguousLength;
                return CopyLocked2D(
                    (out nint scan0, out int pitch, out nint bufferStart, out int bufferLength) =>
                        buffer2D2.Lock2DSize(Buffer2DLockFlags.Read, out scan0, out pitch, out bufferStart, out bufferLength),
                    () => buffer2D2.Unlock2D(),
                    contiguousLength,
                    buf,
                    copyBufferSize,
                    rowBytes);
            }

            using IMF2DBuffer? buffer2D = spBuffer.QueryInterfaceOrNull<IMF2DBuffer>();
            if (buffer2D != null)
            {
                int contiguousLength = buffer2D.ContiguousLength;
                return CopyLocked2D(
                    (out nint scan0, out int pitch) => buffer2D.Lock2D(out scan0, out pitch),
                    () => buffer2D.Unlock2D(),
                    contiguousLength,
                    buf,
                    copyBufferSize,
                    rowBytes);
            }
        }

        return CopyLockedLinear(
            (out nint pData, out int maxLength, out int currentLength) => spBuffer.Lock(out pData, out maxLength, out currentLength),
            () => spBuffer.Unlock(),
            buf,
            copyBufferSize);
    }

    internal static void ValidateCopyArguments(nint destination, int copyBufferSize, int rowBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(copyBufferSize);
        ArgumentOutOfRangeException.ThrowIfNegative(rowBytes);
        if (copyBufferSize > 0 && destination == nint.Zero)
            throw new ArgumentException("Destination buffer pointer cannot be zero.", nameof(destination));
        if (rowBytes > 0 && copyBufferSize % rowBytes != 0)
            throw new ArgumentException("copyBufferSize must be a whole number of rows.", nameof(copyBufferSize));
    }

    internal static int CopyLocked2D(
        Lock2DAction lock2D,
        Action unlock2D,
        int contiguousLength,
        nint destination,
        int copyBufferSize,
        int rowBytes)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes);
        if (copyBufferSize == 0)
            return 0;

        lock2D(out nint scan0, out int pitch);
        try
        {
            return Copy2DBuffer(scan0, pitch, contiguousLength, destination, copyBufferSize, rowBytes);
        }
        finally
        {
            unlock2D();
        }
    }

    internal static int CopyLocked2D(
        Lock2DSizeAction lock2DSize,
        Action unlock2D,
        int contiguousLength,
        nint destination,
        int copyBufferSize,
        int rowBytes)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes);
        if (copyBufferSize == 0)
            return 0;

        lock2DSize(out nint scan0, out int pitch, out nint bufferStart, out int bufferLength);
        try
        {
            return Copy2DBuffer(scan0, pitch, bufferStart, bufferLength, contiguousLength, destination, copyBufferSize, rowBytes);
        }
        finally
        {
            unlock2D();
        }
    }

    internal static int CopyLockedLinear(
        LockLinearAction lockBuffer,
        Action unlockBuffer,
        nint destination,
        int copyBufferSize)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes: 0);
        if (copyBufferSize == 0)
            return 0;

        lockBuffer(out nint pData, out _, out int currentLength);
        try
        {
            return CopyLinearBuffer(pData, currentLength, destination, copyBufferSize);
        }
        finally
        {
            unlockBuffer();
        }
    }

    internal static unsafe int Copy2DBuffer(
        nint scan0,
        int pitch,
        int contiguousLength,
        nint destination,
        int copyBufferSize,
        int rowBytes)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes);
        if (copyBufferSize == 0)
            return 0;

        Validate2DGeometry(scan0, pitch, contiguousLength, copyBufferSize, rowBytes);
        return Copy2DRows(scan0, pitch, destination, copyBufferSize, rowBytes);
    }

    internal static unsafe int Copy2DBuffer(
        nint scan0,
        int pitch,
        nint bufferStart,
        int bufferLength,
        int contiguousLength,
        nint destination,
        int copyBufferSize,
        int rowBytes)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes);
        if (copyBufferSize == 0)
            return 0;

        Validate2DGeometry(scan0, pitch, contiguousLength, copyBufferSize, rowBytes);

        if (bufferStart == nint.Zero)
            throw new InvalidDataException("2D sample buffer returned a null buffer start address.");

        if (bufferLength < copyBufferSize)
            throw new InvalidDataException(
                $"2D sample buffer is smaller than expected ({bufferLength} bytes available, {copyBufferSize} bytes required).");

        int rows = copyBufferSize / rowBytes;
        ulong startAddress = (ulong)(nuint)bufferStart;
        ulong scan0Address = (ulong)(nuint)scan0;
        ulong availableBytes = (ulong)bufferLength;

        if (scan0Address < startAddress || scan0Address - startAddress > availableBytes)
            throw new InvalidDataException("2D sample buffer scanline 0 lies outside the locked buffer range.");

        ulong scan0Offset = scan0Address - startAddress;
        if (pitch >= 0)
        {
            ulong requiredSpan = (ulong)(rows - 1) * (ulong)(uint)pitch + (ulong)(uint)rowBytes;
            if (requiredSpan > availableBytes - scan0Offset)
            {
                throw new InvalidDataException(
                    $"2D sample buffer is too small for {rows} rows at pitch {pitch} ({availableBytes - scan0Offset} bytes available from scanline 0, {requiredSpan} bytes required).");
            }
        }
        else
        {
            ulong absPitch = (ulong)(-(long)pitch);
            ulong offsetToLastRow = (ulong)(rows - 1) * absPitch;
            if (offsetToLastRow > scan0Offset || (ulong)(uint)rowBytes > availableBytes - scan0Offset)
            {
                throw new InvalidDataException(
                    $"2D sample buffer is too small for {rows} bottom-up rows at pitch {pitch} ({availableBytes} bytes available).");
            }
        }

        return Copy2DRows(scan0, pitch, destination, copyBufferSize, rowBytes);
    }

    private static void Validate2DGeometry(nint scan0, int pitch, int contiguousLength, int copyBufferSize, int rowBytes)
    {
        if (rowBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowBytes), rowBytes, "Row byte size must be positive for a 2D copy.");

        if (scan0 == nint.Zero)
            throw new InvalidDataException("2D sample buffer returned a null base address.");

        if (Math.Abs((long)pitch) < rowBytes)
            throw new InvalidDataException($"2D sample buffer pitch ({pitch}) is smaller than the row size ({rowBytes} bytes).");

        if (contiguousLength < copyBufferSize)
            throw new InvalidDataException(
                $"2D sample buffer contiguous length is smaller than expected ({contiguousLength} bytes available, {copyBufferSize} bytes required).");
    }

    private static unsafe int Copy2DRows(nint scan0, int pitch, nint destination, int copyBufferSize, int rowBytes)
    {
        int rows = copyBufferSize / rowBytes;
        if (pitch == rowBytes)
        {
            Buffer.MemoryCopy((void*)scan0, (void*)destination, copyBufferSize, copyBufferSize);
        }
        else
        {
            // scan0 is the first (top) row and pitch may be negative for bottom-up images,
            // so scan0 + y * pitch addresses row y in both cases.
            for (int y = 0; y < rows; y++)
            {
                Buffer.MemoryCopy(
                    (void*)(scan0 + (nint)y * pitch),
                    (void*)(destination + (nint)y * rowBytes),
                    rowBytes,
                    rowBytes);
            }
        }

        return copyBufferSize;
    }

    internal static unsafe int CopyLinearBuffer(nint source, int sourceLength, nint destination, int copyBufferSize)
    {
        ValidateCopyArguments(destination, copyBufferSize, rowBytes: 0);
        if (copyBufferSize == 0)
            return 0;

        if (source == nint.Zero)
            throw new InvalidDataException("Sample buffer returned a null base address.");

        if (sourceLength < copyBufferSize)
            throw new InvalidDataException(
                $"Sample buffer is smaller than expected ({sourceLength} bytes available, {copyBufferSize} bytes required).");

        Buffer.MemoryCopy((void*)source, (void*)destination, copyBufferSize, copyBufferSize);
        return copyBufferSize;
    }
}
