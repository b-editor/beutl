using Beutl.Embedding.MediaFoundation.Decoding;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
public class SampleUtilitiesTests
{
    [Test]
    public unsafe void CopyLockedLinear_ValidBuffer_CopiesBytesAndUnlocks()
    {
        byte[] source = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        byte[] destination = new byte[8];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint src = (nint)srcPtr;
            int copied = SampleUtilities.CopyLockedLinear(
                (out nint data, out int maxLen, out int currentLen) =>
                {
                    data = src;
                    maxLen = source.Length;
                    currentLen = source.Length;
                },
                () => unlockCount++,
                (nint)dstPtr,
                destination.Length);

            Assert.Multiple(() =>
            {
                Assert.That(copied, Is.EqualTo(destination.Length));
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.EqualTo(source[..destination.Length]));
            });
        }
    }

    [TestCase(7, false, TestName = "Linear_CurrentLengthSmallerThanCopySize_ThrowsAndUnlocks")]
    [TestCase(-1, false, TestName = "Linear_NegativeCurrentLength_ThrowsAndUnlocks")]
    [TestCase(8, true, TestName = "Linear_NullSourcePointer_ThrowsAndUnlocks")]
    public unsafe void CopyLockedLinear_InvalidBounds_ThrowsInvalidDataAndAlwaysUnlocks(int currentLength, bool nullSource)
    {
        byte[] source = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] destination = [0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint src = nullSource ? nint.Zero : (nint)srcPtr;
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLockedLinear(
                    (out nint data, out int maxLen, out int currentLen) =>
                    {
                        data = src;
                        maxLen = source.Length;
                        currentLen = currentLength;
                    },
                    () => unlockCount++,
                    dst,
                    destination.Length));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0xAA));
            });
        }
    }

    [TestCase(4, TestName = "2D_TightPitch_CopiesRowsAndUnlocks")]
    [TestCase(8, TestName = "2D_PaddedPositivePitch_CopiesRowsAndUnlocks")]
    [TestCase(-8, TestName = "2D_BottomUpNegativePitch_CopiesRowsAndUnlocks")]
    public unsafe void CopyLocked2D_ValidPitch_CopiesExpectedRowsAndUnlocks(int pitch)
    {
        const int rowBytes = 4;
        const int rows = 3;
        int stride = Math.Abs(pitch);
        byte[] source = new byte[stride * rows];
        byte[] expected = new byte[rowBytes * rows];

        for (int y = 0; y < rows; y++)
        {
            int srcRowOffset = pitch > 0 ? y * stride : (rows - 1 - y) * stride;
            for (int x = 0; x < rowBytes; x++)
            {
                byte value = (byte)(y * 16 + x + 1);
                source[srcRowOffset + x] = value;
                expected[y * rowBytes + x] = value;
            }
        }

        byte[] destination = new byte[rowBytes * rows];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint scan0 = pitch > 0 ? (nint)srcPtr : (nint)(srcPtr + (rows - 1) * stride);
            int copied = SampleUtilities.CopyLocked2D(
                (out nint s0, out int p) =>
                {
                    s0 = scan0;
                    p = pitch;
                },
                () => unlockCount++,
                contiguousLength: destination.Length,
                (nint)dstPtr,
                destination.Length,
                rowBytes);

            Assert.Multiple(() =>
            {
                Assert.That(copied, Is.EqualTo(destination.Length));
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.EqualTo(expected));
            });
        }
    }

    [TestCase(4, TestName = "2DSize_TightPitch_CopiesRowsAndUnlocks")]
    [TestCase(8, TestName = "2DSize_PaddedPositivePitch_CopiesRowsAndUnlocks")]
    [TestCase(-8, TestName = "2DSize_BottomUpNegativePitch_CopiesRowsAndUnlocks")]
    public unsafe void CopyLocked2DSize_ValidPitchAndLength_CopiesExpectedRowsAndUnlocks(int pitch)
    {
        const int rowBytes = 4;
        const int rows = 3;
        int stride = Math.Abs(pitch);
        byte[] source = new byte[stride * rows];
        byte[] expected = new byte[rowBytes * rows];

        for (int y = 0; y < rows; y++)
        {
            int srcRowOffset = pitch > 0 ? y * stride : (rows - 1 - y) * stride;
            for (int x = 0; x < rowBytes; x++)
            {
                byte value = (byte)(y * 16 + x + 1);
                source[srcRowOffset + x] = value;
                expected[y * rowBytes + x] = value;
            }
        }

        byte[] destination = new byte[rowBytes * rows];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint bufferStart = (nint)srcPtr;
            nint scan0 = pitch > 0 ? bufferStart : (nint)(srcPtr + (rows - 1) * stride);
            int copied = SampleUtilities.CopyLocked2D(
                (out nint s0, out int p, out nint start, out int length) =>
                {
                    s0 = scan0;
                    p = pitch;
                    start = bufferStart;
                    length = source.Length;
                },
                () => unlockCount++,
                contiguousLength: destination.Length,
                (nint)dstPtr,
                destination.Length,
                rowBytes);

            Assert.Multiple(() =>
            {
                Assert.That(copied, Is.EqualTo(destination.Length));
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.EqualTo(expected));
            });
        }
    }

    [TestCase(0, false, TestName = "2D_ZeroPitch_ThrowsAndUnlocks")]
    [TestCase(3, false, TestName = "2D_PositivePitchSmallerThanRowBytes_ThrowsAndUnlocks")]
    [TestCase(-3, false, TestName = "2D_NegativePitchSmallerThanRowBytes_ThrowsAndUnlocks")]
    [TestCase(4, true, TestName = "2D_NullScan0_ThrowsAndUnlocks")]
    public unsafe void CopyLocked2D_InvalidPitchOrNullScan0_ThrowsInvalidDataAndAlwaysUnlocks(int pitch, bool nullScan0)
    {
        const int rowBytes = 4;
        byte[] source = new byte[16];
        byte[] destination = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint scan0 = nullScan0 ? nint.Zero : (nint)srcPtr;
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLocked2D(
                    (out nint s0, out int p) =>
                    {
                        s0 = scan0;
                        p = pitch;
                    },
                    () => unlockCount++,
                    contiguousLength: destination.Length,
                    dst,
                    destination.Length,
                    rowBytes));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0xBB));
            });
        }
    }

    [TestCase(4, 8, TestName = "2D_TightPitchWithTooFewRows_ThrowsAndUnlocks")]
    [TestCase(8, 8, TestName = "2D_PaddedPitchWithTooFewRows_ThrowsAndUnlocks")]
    [TestCase(-8, 8, TestName = "2D_BottomUpPitchWithTooFewRows_ThrowsAndUnlocks")]
    [TestCase(4, -1, TestName = "2D_NegativeContiguousLength_ThrowsAndUnlocks")]
    public unsafe void CopyLocked2D_ContiguousLengthSmallerThanCopySize_ThrowsInvalidDataAndAlwaysUnlocks(int pitch, int contiguousLength)
    {
        const int rowBytes = 4;
        const int rows = 3;
        int stride = Math.Abs(pitch);
        byte[] source = new byte[stride * rows];
        byte[] destination = Enumerable.Repeat((byte)0xCC, rowBytes * rows).ToArray();
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint scan0 = pitch > 0 ? (nint)srcPtr : (nint)(srcPtr + (rows - 1) * stride);
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLocked2D(
                    (out nint s0, out int p) =>
                    {
                        s0 = scan0;
                        p = pitch;
                    },
                    () => unlockCount++,
                    contiguousLength,
                    dst,
                    destination.Length,
                    rowBytes));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0xCC));
            });
        }
    }

    [TestCase(8, 16, 12, 0, TestName = "2DSize_PositivePaddedPitchTooFewRows_ThrowsAndUnlocks")]
    [TestCase(-8, 16, 12, 8, TestName = "2DSize_NegativePaddedPitchTooFewRows_ThrowsAndUnlocks")]
    [TestCase(-8, 19, 12, 16, TestName = "2DSize_NegativePitchTopRowExtendsPastEnd_ThrowsAndUnlocks")]
    [TestCase(8, 24, 8, 0, TestName = "2DSize_ContiguousLengthSmallerThanCopySize_ThrowsAndUnlocks")]
    [TestCase(4, 12, 12, 16, TestName = "2DSize_Scan0PastBufferEnd_ThrowsAndUnlocks")]
    [TestCase(4, -1, 12, 0, TestName = "2DSize_NegativeBufferLength_ThrowsAndUnlocks")]
    public unsafe void CopyLocked2DSize_InsufficientLockedRangeOrLength_ThrowsInvalidDataAndAlwaysUnlocks(
        int pitch,
        int bufferLength,
        int contiguousLength,
        int scan0Offset)
    {
        const int rowBytes = 4;
        const int rows = 3;
        byte[] source = new byte[32];
        byte[] destination = Enumerable.Repeat((byte)0xDD, rowBytes * rows).ToArray();
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint bufferStart = (nint)srcPtr;
            nint scan0 = (nint)(srcPtr + scan0Offset);
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLocked2D(
                    (out nint s0, out int p, out nint start, out int length) =>
                    {
                        s0 = scan0;
                        p = pitch;
                        start = bufferStart;
                        length = bufferLength;
                    },
                    () => unlockCount++,
                    contiguousLength,
                    dst,
                    destination.Length,
                    rowBytes));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0xDD));
            });
        }
    }

    [Test]
    public unsafe void CopyLocked2DSize_NullBufferStart_ThrowsInvalidDataAndAlwaysUnlocks()
    {
        byte[] source = new byte[12];
        byte[] destination = Enumerable.Repeat((byte)0xEE, 12).ToArray();
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint scan0 = (nint)srcPtr;
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLocked2D(
                    (out nint s0, out int p, out nint start, out int length) =>
                    {
                        s0 = scan0;
                        p = 4;
                        start = nint.Zero;
                        length = source.Length;
                    },
                    () => unlockCount++,
                    contiguousLength: destination.Length,
                    dst,
                    destination.Length,
                    rowBytes: 4));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0xEE));
            });
        }
    }

    [Test]
    public unsafe void CopyLocked2D_IntMinValuePitchSingleRow_DoesNotOverflowMathAbs()
    {
        byte[] source = [0x11, 0x22, 0x33, 0x44];
        byte[] destination = new byte[4];
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint scan0 = (nint)srcPtr;
            int copied = SampleUtilities.CopyLocked2D(
                (out nint s0, out int p, out nint start, out int length) =>
                {
                    s0 = scan0;
                    p = int.MinValue;
                    start = scan0;
                    length = source.Length;
                },
                () => unlockCount++,
                contiguousLength: destination.Length,
                (nint)dstPtr,
                destination.Length,
                rowBytes: 4);

            Assert.Multiple(() =>
            {
                Assert.That(copied, Is.EqualTo(4));
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.EqualTo(source));
            });
        }
    }

    [Test]
    public unsafe void CopyLocked2DSize_IntMinValuePitchMultipleRows_ThrowsInvalidDataWithoutOverflow()
    {
        byte[] source = new byte[8];
        byte[] destination = Enumerable.Repeat((byte)0x77, 8).ToArray();
        int unlockCount = 0;

        fixed (byte* srcPtr = source)
        fixed (byte* dstPtr = destination)
        {
            nint bufferStart = (nint)srcPtr;
            nint scan0 = (nint)(srcPtr + 4);
            nint dst = (nint)dstPtr;
            Assert.Throws<InvalidDataException>(() =>
                SampleUtilities.CopyLocked2D(
                    (out nint s0, out int p, out nint start, out int length) =>
                    {
                        s0 = scan0;
                        p = int.MinValue;
                        start = bufferStart;
                        length = source.Length;
                    },
                    () => unlockCount++,
                    contiguousLength: destination.Length,
                    dst,
                    destination.Length,
                    rowBytes: 4));

            Assert.Multiple(() =>
            {
                Assert.That(unlockCount, Is.EqualTo(1));
                Assert.That(destination, Is.All.EqualTo((byte)0x77));
            });
        }
    }

    [TestCase(10, 4, typeof(ArgumentException), TestName = "Validate_SizeNotMultipleOfRowBytes_ThrowsArgumentException")]
    [TestCase(-4, 4, typeof(ArgumentOutOfRangeException), TestName = "Validate_NegativeCopySize_ThrowsArgumentOutOfRangeException")]
    [TestCase(8, -4, typeof(ArgumentOutOfRangeException), TestName = "Validate_NegativeRowBytes_ThrowsArgumentOutOfRangeException")]
    public void ValidateCopyArguments_RejectsInvalidBufferGeometry(int copyBufferSize, int rowBytes, Type expectedException)
    {
        Assert.Throws(expectedException, () => SampleUtilities.ValidateCopyArguments(new nint(1), copyBufferSize, rowBytes));
    }
}
