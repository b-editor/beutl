using System.Numerics;
using System.Text;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine;

public class CubeFileTests
{
    private static CubeFile MakeIdentity1D(int size = 4)
    {
        var data = new Vector3[size];
        for (int i = 0; i < size; i++)
        {
            float v = i / (float)(size - 1);
            data[i] = new Vector3(v, v, v);
        }

        return new CubeFile
        {
            Title = "identity-1d",
            Dimention = CubeFileDimension.OneDimension,
            Size = size,
            Min = Vector3.Zero,
            Max = Vector3.One,
            Data = data,
        };
    }

    private static CubeFile MakeIdentity3D(int size = 2)
    {
        var data = new Vector3[size * size * size];
        for (int z = 0; z < size; z++)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int index = x + y * size + z * size * size;
                    data[index] = new Vector3(
                        x / (float)(size - 1),
                        y / (float)(size - 1),
                        z / (float)(size - 1));
                }
            }
        }

        return new CubeFile
        {
            Title = "identity-3d",
            Dimention = CubeFileDimension.ThreeDimension,
            Size = size,
            Min = Vector3.Zero,
            Max = Vector3.One,
            Data = data,
        };
    }

    [Test]
    public void Equals_DifferentInstance_False()
    {
        // CubeFile.Equals は ReferenceEquals 比較なので、内容が同じでも別インスタンスは不一致
        CubeFile a = MakeIdentity1D();
        CubeFile b = MakeIdentity1D();
        Assert.That(a.Equals(b), Is.False);
    }

    [Test]
    public void Equals_NullOrOtherObject_False()
    {
        CubeFile cube = MakeIdentity1D();
        CubeFile? nullCube = null;
        object? otherObject = "not a cube";
        Assert.Multiple(() =>
        {
            Assert.That(cube.Equals(nullCube), Is.False);
            Assert.That(cube.Equals(otherObject), Is.False);
        });
    }

    [Test]
    public void ToLUT_OnNonOneDimension_Throws()
    {
        CubeFile cube = MakeIdentity3D();
        var r = new byte[256];
        var g = new byte[256];
        var b = new byte[256];
        Assert.Throws<InvalidOperationException>(() => cube.ToLUT(1f, r, g, b));
    }

    [Test]
    public void ToLUT_InvalidArrayLength_Throws()
    {
        CubeFile cube = MakeIdentity1D();
        var r = new byte[100];
        var g = new byte[256];
        var b = new byte[256];
        Assert.Throws<ArgumentException>(() => cube.ToLUT(1f, r, g, b));
    }

    [TestCase(1f)]
    [TestCase(0f)]
    public void ToLUT_OfAnIdentity_KeepsTheRampAtAnyStrength(float strength)
    {
        CubeFile cube = MakeIdentity1D(size: 256);
        var r = new byte[256];
        var g = new byte[256];
        var b = new byte[256];

        cube.ToLUT(strength, r, g, b);

        // 恒等LUTでは、strengthによらず各チャネルは入力と等しくなる
        for (int i = 0; i < 256; i++)
        {
            Assert.That(r[i], Is.EqualTo((byte)i));
            Assert.That(g[i], Is.EqualTo((byte)i));
            Assert.That(b[i], Is.EqualTo((byte)i));
        }
    }

    [TestCase(2)]
    [TestCase(3)]
    [TestCase(17)]
    [TestCase(1024)]
    public void ToLUT_IdentityOfAnySize_PreservesEveryByte(int size)
    {
        CubeFile cube = MakeIdentity1D(size);
        var r = new byte[256];
        var g = new byte[256];
        var b = new byte[256];

        cube.ToLUT(1f, r, g, b);

        for (int i = 0; i < 256; i++)
        {
            Assert.That(r[i], Is.EqualTo((byte)i));
            Assert.That(g[i], Is.EqualTo((byte)i));
            Assert.That(b[i], Is.EqualTo((byte)i));
        }
    }

    [TestCase(2)]
    [TestCase(3)]
    [TestCase(17)]
    [TestCase(33)]
    public void TrilinearInterplate_IdentityEdgeRamps_PreserveEveryByte(int size)
    {
        CubeFile cube = MakeIdentity3D(size);

        for (int axis = 0; axis < 3; axis++)
        {
            byte[] input = [255, 255, 255];
            for (int value = 0; value < 256; value++)
            {
                input[axis] = (byte)value;
                var expected = new Vector3(input[0], input[1], input[2]) / 255f;
                Vector3 actual = cube.TrilinearInterplate(input[0], input[1], input[2]);

                Assert.Multiple(() =>
                {
                    Assert.That(actual.X, Is.EqualTo(expected.X).Within(0.000001f), $"axis={axis}, value={value}, red");
                    Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.000001f), $"axis={axis}, value={value}, green");
                    Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(0.000001f), $"axis={axis}, value={value}, blue");
                });
            }
        }
    }

    [TestCase(2)]
    [TestCase(3)]
    [TestCase(17)]
    [TestCase(33)]
    public void TrilinearInterplate_Endpoints_ReturnCornerValues(int size)
    {
        CubeFile cube = MakeIdentity3D(size);

        foreach (byte red in new byte[] { 0, 255 })
        {
            foreach (byte green in new byte[] { 0, 255 })
            {
                foreach (byte blue in new byte[] { 0, 255 })
                {
                    var expected = new Vector3(red, green, blue) / 255f;
                    Vector3 actual = cube.TrilinearInterplate(red, green, blue);

                    Assert.That(actual, Is.EqualTo(expected));
                }
            }
        }
    }

    [Test]
    public void TrilinearInterplate_WeighsEachCornerByItsDistance()
    {
        // 51, 102 and 204 lie 0.2, 0.4 and 0.8 of the way along the axes of a 2x2x2 LUT.
        const float x = 0.2f, y = 0.4f, z = 0.8f;

        for (int corner = 0; corner < 8; corner++)
        {
            var data = new Vector3[8];
            data[corner] = Vector3.One;
            var cube = new CubeFile
            {
                Title = "one-corner",
                Dimention = CubeFileDimension.ThreeDimension,
                Size = 2,
                Min = Vector3.Zero,
                Max = Vector3.One,
                Data = data,
            };

            float expected = ((corner & 1) != 0 ? x : 1 - x)
                * ((corner & 2) != 0 ? y : 1 - y)
                * ((corner & 4) != 0 ? z : 1 - z);
            Vector3 actual = cube.TrilinearInterplate(51, 102, 204);

            Assert.That(Vector3.Distance(actual, new Vector3(expected)), Is.LessThan(0.00001f), $"corner={corner}");
        }
    }

    [Test]
    public void FromStream_Parses1DCubeHeader()
    {
        const string content =
            """
            TITLE "Test1D"
            LUT_1D_SIZE 4
            DOMAIN_MIN 0 0 0
            DOMAIN_MAX 1 1 1
            0.0 0.0 0.0
            0.33 0.33 0.33
            0.66 0.66 0.66
            1.0 1.0 1.0
            """;
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        CubeFile cube = CubeFile.FromStream(ms);

        Assert.Multiple(() =>
        {
            Assert.That(cube.Title, Is.EqualTo("Test1D"));
            Assert.That(cube.Dimention, Is.EqualTo(CubeFileDimension.OneDimension));
            Assert.That(cube.Size, Is.EqualTo(4));
            Assert.That(cube.Data, Has.Length.EqualTo(4));
            Assert.That(cube.Min, Is.EqualTo(Vector3.Zero));
            Assert.That(cube.Max, Is.EqualTo(new Vector3(1f, 1f, 1f)));
        });
    }

    [TestCase("\t", "")]
    [TestCase("  ", "")]
    [TestCase(" ", " ")]
    [TestCase(" \t ", "\t")]
    public void FromStream_AcceptsAnyWhitespaceBetweenValues(string separator, string padding)
    {
        string Row(params string[] values) => padding + string.Join(separator, values) + padding;
        string content = string.Join("\r\n",
            Row("TITLE", "\"Two words\""),
            Row("LUT_1D_SIZE", "2"),
            Row("DOMAIN_MIN", "-1", "-1", "-1"),
            Row("DOMAIN_MAX", "2", "3", "4"),
            padding,
            Row("0", "0.5", "1"),
            Row("1", "0.5", "0"));
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(content));

        CubeFile cube = CubeFile.FromStream(ms);

        Assert.Multiple(() =>
        {
            Assert.That(cube.Title, Is.EqualTo("Two words"));
            Assert.That(cube.Min, Is.EqualTo(new Vector3(-1)));
            Assert.That(cube.Max, Is.EqualTo(new Vector3(2, 3, 4)));
            Assert.That(cube.Data, Is.EqualTo(new[] { new Vector3(0, 0.5f, 1), new Vector3(1, 0.5f, 0) }));
        });
    }

    [Test]
    public void CubeSource_BumpsTheVersionWhenTheNextFileCannotBeRead()
    {
        var source = new CubeSource();
        source.ReadFrom(DataUri("LUT_1D_SIZE 2\n0 0 0\n1 1 1\n"));
        using CubeSource.Resource resource = source.ToResource(CompositionContext.Default);
        Assert.That(resource.Cube, Is.Not.Null);
        int version = resource.Version;

        source.ReadFrom(DataUri("not a cube"));
        bool versionBumped = false;
        resource.Reconcile(source, CompositionContext.Default, ref versionBumped);

        Assert.Multiple(() =>
        {
            Assert.That(resource.Cube, Is.Null);
            Assert.That(versionBumped, Is.True);
            Assert.That(resource.Version, Is.GreaterThan(version));
        });

        static Uri DataUri(string text)
            => new("data:text/plain;base64," + Convert.ToBase64String(Encoding.ASCII.GetBytes(text)));
    }
}
