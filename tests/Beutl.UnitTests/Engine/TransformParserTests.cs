using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Utilities;

namespace Beutl.UnitTests.Engine;

public class TransformParserTests
{
    [Test]
    public void ParseFuncs()
    {
        string data = "scale(1,2) translate(3px,4px) rotate(5deg) skew(6deg,7deg)";
        Matrix expected = Matrix.Identity
            .Prepend(Matrix.CreateScale(1, 2))
            .Prepend(Matrix.CreateTranslation(3, 4))
            .Prepend(Matrix.CreateRotation(MathUtilities.Deg2Rad(5))
            .Prepend(Matrix.CreateSkew(MathUtilities.Deg2Rad(6), MathUtilities.Deg2Rad(7))));
        Matrix actual = Matrix.Parse(data);

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    [TestCase("matrix(1,2,3,4,5,6)", 1, 2, 0, 3, 4, 0, 5, 6, 1)]
    [TestCase("matrix(1,2,3,4,5,6,7,8,9)", 1, 2, 3, 4, 5, 6, 7, 8, 9)]
    public void ParseMatrix(string data,
        float m11, float m12, float m13,
        float m21, float m22, float m23,
        float m31, float m32, float m33)
    {
        var expected = new Matrix(m11, m12, m13, m21, m22, m23, m31, m32, m33);
        Matrix actual = Matrix.Parse(data);

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void ParseExponentNotation()
    {
        var affine = new Matrix(1.13E-13f, -2.5E-7f, 3E+12f, 1f, -4E+10f, 5f);
        var perspective = new Matrix(1f, 0f, 1E-6f, 0f, 1f, 0f, 2f, 3f, 1f);

        Assert.That(affine.ToString(), Does.Contain("E-"));
        Assert.That(Matrix.Parse(affine.ToString()), Is.EqualTo(affine));
        Assert.That(Matrix.Parse(perspective.ToString()), Is.EqualTo(perspective));
        Assert.That(Matrix.Parse("translate(1.5e2px, -2E-1px)"), Is.EqualTo(Matrix.CreateTranslation(150f, -0.2f)));
        Assert.That(Matrix.Parse("rotate(9e+1deg)"), Is.EqualTo(Matrix.Parse("rotate(90deg)")));
    }

    [TestCase("scale(1e)")]
    [TestCase("scale(1e+)")]
    [TestCase("scale(e2)")]
    public void RejectIncompleteExponent(string data)
    {
        Assert.Throws<FormatException>(() => Matrix.Parse(data));
    }
}
