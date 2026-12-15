namespace Beutl.Graphics3DTests;

[TestFixture]
public sealed class GoldenImageTests
{
    [Test]
    public void IdenticalPicturesPass()
    {
        LinearImage expected = LinearImage.Filled(8, 6, 0.3f, 0.5f, 0.7f);
        var actual = new LinearImage(expected.Width, expected.Height, (float[])expected.Pixels.Clone());

        GoldenComparison comparison = GoldenImage.Compare(expected, actual);

        Assert.That(comparison.Passes, Is.True);
        Assert.That(comparison.MeanError, Is.Zero);
        Assert.That(comparison.OutlierRatio, Is.Zero);
        Assert.That(comparison.MaxDifference, Is.Zero);
    }

    [Test]
    public void TwoPercentOfPixelsDifferingByPointTwoFailBecauseOfOutlierRatio()
    {
        LinearImage expected = LinearImage.Filled(10, 10, 0.4f, 0.4f, 0.4f);
        var actualPixels = (float[])expected.Pixels.Clone();
        actualPixels[0] = 0.6f;
        actualPixels[4] = 0.6f;
        var actual = new LinearImage(expected.Width, expected.Height, actualPixels);

        GoldenComparison comparison = GoldenImage.Compare(expected, actual);

        Assert.Multiple(() =>
        {
            Assert.That(comparison.Passes, Is.False);
            Assert.That(comparison.OutlierCount, Is.EqualTo(2));
            Assert.That(comparison.OutlierRatio, Is.EqualTo(0.02).Within(1e-12));
            Assert.That(comparison.OutliersWithinLimit, Is.False);
            Assert.That(comparison.MeansWithinLimit, Is.True);
            Assert.That(comparison.FailureReasons(), Does.Contain("OutlierRatio"));
        });
    }

    [Test]
    public void EveryPixelDifferingByPointZeroOneFailsBecauseOfMeanError()
    {
        LinearImage expected = LinearImage.Filled(8, 8, 0.3f, 0.3f, 0.3f);
        var actualPixels = new float[expected.Pixels.Length];
        for (int i = 0; i < actualPixels.Length; i += 4)
        {
            actualPixels[i] = 0.31f;
            actualPixels[i + 1] = 0.31f;
            actualPixels[i + 2] = 0.31f;
            actualPixels[i + 3] = 1f;
        }

        var actual = new LinearImage(expected.Width, expected.Height, actualPixels);
        GoldenComparison comparison = GoldenImage.Compare(expected, actual);

        Assert.Multiple(() =>
        {
            Assert.That(comparison.Passes, Is.False);
            Assert.That(comparison.OutlierRatio, Is.Zero);
            Assert.That(comparison.OutliersWithinLimit, Is.True);
            Assert.That(comparison.MeanError, Is.GreaterThan(GoldenImage.MaxMeanError));
            Assert.That(comparison.MeansWithinLimit, Is.False);
            Assert.That(comparison.FailureReasons(), Does.Contain("MeanError"));
        });
    }

    [Test]
    public void DifferentSizesFailWithBothSizesInTheMessage()
    {
        LinearImage expected = LinearImage.Filled(4, 3, 0.2f, 0.4f, 0.6f);
        LinearImage actual = LinearImage.Filled(5, 2, 0.2f, 0.4f, 0.6f);

        var exception = Assert.Throws<InvalidOperationException>(() => GoldenImage.Compare(expected, actual));

        Assert.That(exception!.Message, Does.Contain("4x3"));
        Assert.That(exception.Message, Does.Contain("5x2"));
    }

    [TestCase(1.5f)]
    [TestCase(float.NaN)]
    public void UpdateModeRejectsAPictureWithUnusableValues(float value)
    {
        LinearImage valid = LinearImage.Filled(8, 8, 1f, 0.5f, 0f);
        LinearImage invalid = LinearImage.Filled(8, 8, 0.5f, value, 0.5f);

        Assert.That(() => GoldenImage.EnsureNotClipped("valid", valid), Throws.Nothing);
        Assert.That(() => GoldenImage.EnsureNotClipped("invalid", invalid), Throws.InvalidOperationException);
    }

    [Test]
    public void SavingAndLoadingReturnsTheValuesWithinOneEightBitStep()
    {
        string directory = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "golden-image-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "roundtrip.png");
        try
        {
            float[] samples =
            [
                0f, 0.002f, 0.01f, 0.04f, 0.2f, 0.35f, 0.5f, 0.65f, 0.8f, 0.95f, 0.999f, 1f,
            ];
            const int width = 4;
            const int height = 3;
            var pixels = new float[width * height * 4];
            for (int i = 0; i < width * height; i++)
            {
                pixels[i * 4] = samples[i % samples.Length];
                pixels[i * 4 + 1] = samples[(i + 3) % samples.Length];
                pixels[i * 4 + 2] = samples[(i + 7) % samples.Length];
                pixels[i * 4 + 3] = 1f;
            }

            var original = new LinearImage(width, height, pixels);
            GoldenImage.SavePng(path, original);
            LinearImage loaded = GoldenImage.LoadPng(path);

            Assert.That(loaded.Width, Is.EqualTo(width));
            Assert.That(loaded.Height, Is.EqualTo(height));
            for (int i = 0; i < width * height; i++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    float before = pixels[i * 4 + channel];
                    float after = loaded.Pixels[i * 4 + channel];
                    float beforeSrgb = GoldenImage.LinearToSrgb(before);
                    float afterSrgb = GoldenImage.LinearToSrgb(after);
                    Assert.That(
                        MathF.Abs(afterSrgb - beforeSrgb),
                        Is.LessThanOrEqualTo((1f / 255f) + 1e-5f),
                        $"pixel {i} channel {channel}: {before} -> {after}");
                }

                Assert.That(loaded.Pixels[i * 4 + 3], Is.EqualTo(1f));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
