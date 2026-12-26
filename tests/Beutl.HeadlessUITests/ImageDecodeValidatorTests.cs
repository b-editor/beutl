using Beutl.Editor.Services;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ImageDecodeValidatorTests
{
    [Test]
    public void RejectsDimensionsBeforeFullDecode()
    {
        Assert.DoesNotThrow(() =>
            ImageDecodeValidator.Validate(new SKImageInfo(8_192, 2_048, SKColorType.Rgba8888, SKAlphaType.Premul))
        );
        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidDataException>(() =>
                ImageDecodeValidator.Validate(new SKImageInfo(8_193, 1, SKColorType.Rgba8888, SKAlphaType.Premul))
            );
            Assert.Throws<InvalidDataException>(() =>
                ImageDecodeValidator.Validate(new SKImageInfo(4_097, 4_097, SKColorType.Rgba8888, SKAlphaType.Premul))
            );
        });
    }

    [Test]
    public void RejectsEncodedLengthBeforeReading()
    {
        using var stream = new LengthGuardStream(10);

        Assert.Throws<InvalidDataException>(() => ImageDecodeValidator.ValidateEncoded(stream, maxEncodedBytes: 9));
        Assert.That(stream.ReadCount, Is.EqualTo(0));
    }

    private sealed class LengthGuardStream(long length) : Stream
    {
        public int ReadCount { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCount++;
            throw new InvalidOperationException("The validator must reject by length before reading.");
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = offset;

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
