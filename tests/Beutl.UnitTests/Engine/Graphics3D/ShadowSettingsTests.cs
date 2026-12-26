using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Moq;
using static Beutl.UnitTests.Engine.Graphics3D.Graphics3DTestDevices;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class ShadowSettingsTests
{
    [Test]
    public void Defaults_AreOneForSoftnessAndStandardForResolution()
    {
        Assert.Multiple(() =>
        {
            Assert.That(new DirectionalLight3D().ShadowSoftness.Value, Is.EqualTo(1f));
            Assert.That(new SpotLight3D().ShadowSoftness.Value, Is.EqualTo(1f));
            Assert.That(new PointLight3D().ShadowSoftness.Value, Is.EqualTo(1f));
            Assert.That(new Scene3D().ShadowResolution.Value, Is.EqualTo(ShadowResolution.Standard));
        });
    }

    [Test]
    public void ShadowInfo_Stays128BytesWithSoftnessAtOffset100()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Marshal.SizeOf<ShadowInfo>(), Is.EqualTo(128));
            Assert.That(Marshal.OffsetOf<ShadowInfo>(nameof(ShadowInfo.Softness)).ToInt32(), Is.EqualTo(100));
        });
    }

    [Test]
    public void ShadowResolution_EnumOrderAndSizes()
    {
        Assert.Multiple(() =>
        {
            Assert.That((int)ShadowResolution.Low, Is.EqualTo(0));
            Assert.That((int)ShadowResolution.Standard, Is.EqualTo(1));
            Assert.That((int)ShadowResolution.High, Is.EqualTo(2));

            Assert.That(ShadowManager.GetShadowMapSize(ShadowResolution.Low), Is.EqualTo(1024));
            Assert.That(ShadowManager.GetShadowMapSize(ShadowResolution.Standard), Is.EqualTo(2048));
            Assert.That(ShadowManager.GetShadowMapSize(ShadowResolution.High), Is.EqualTo(4096));

            Assert.That(ShadowManager.GetCubeFaceSize(ShadowResolution.Low), Is.EqualTo(512));
            Assert.That(ShadowManager.GetCubeFaceSize(ShadowResolution.Standard), Is.EqualTo(1024));
            Assert.That(ShadowManager.GetCubeFaceSize(ShadowResolution.High), Is.EqualTo(2048));
        });
    }

    [Test]
    public void SoftnessSanitize_ReplacesNonFiniteWithOneAndClampsTheRest()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ShadowManager.SanitizeSoftness(float.NaN), Is.EqualTo(1f));
            Assert.That(ShadowManager.SanitizeSoftness(float.PositiveInfinity), Is.EqualTo(1f));
            Assert.That(ShadowManager.SanitizeSoftness(float.NegativeInfinity), Is.EqualTo(1f));
            Assert.That(ShadowManager.SanitizeSoftness(-5f), Is.EqualTo(0f));
            Assert.That(ShadowManager.SanitizeSoftness(0f), Is.EqualTo(0f));
            Assert.That(ShadowManager.SanitizeSoftness(10f), Is.EqualTo(10f));
            Assert.That(ShadowManager.SanitizeSoftness(25f), Is.EqualTo(20f));
        });
    }

    [Test]
    public void DeviceClamp_NeverClampsBelowStandardAndIgnoresUnreportedLimits()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ShadowManager.ClampToDeviceLimit(4096, 2048, 2048), Is.EqualTo(2048));
            Assert.That(
                ShadowManager.ClampToDeviceLimit(4096, 1024, 2048),
                Is.EqualTo(2048),
                "an unreported/small limit must not clamp below the Standard size"
            );
            Assert.That(
                ShadowManager.ClampToDeviceLimit(1024, 1500, 2048),
                Is.EqualTo(1024),
                "Low is below Standard by design and must stay Low"
            );
            Assert.That(ShadowManager.ClampToDeviceLimit(4096, 0, 2048), Is.EqualTo(4096));
            Assert.That(ShadowManager.ClampToDeviceLimit(4096, -1, 2048), Is.EqualTo(4096));
        });
    }

    [Test]
    public void FailedHigh2DAllocation_KeepsStandardMapsAndIsNotRetriedForTheSameRequest()
    {
        Mock<IGraphicsContext> device = LooseDevice(attachment: 4096, cube: 2048);
        using var manager = new ShadowManager(device.Object, Mock.Of<IShaderCompiler>());
        manager.Initialize();
        ITextureArray? standardArray = manager.ShadowMapArray;
        device
            .Setup(c => c.CreateTextureArray(4096, 4096, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float))
            .Throws(new InvalidOperationException("the device declined"));

        manager.EnsureShadowMap2DResolution(ShadowResolution.High);

        Assert.Multiple(() =>
        {
            Assert.That(manager.ShadowMapSize2D, Is.EqualTo(2048));
            Assert.That(manager.ShadowMapArray, Is.SameAs(standardArray));
        });

        manager.EnsureShadowMap2DResolution(ShadowResolution.High);
        device.Verify(
            c => c.CreateTextureArray(4096, 4096, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float),
            Times.Once,
            "the same failed request must not be retried every frame"
        );

        manager.EnsureShadowMap2DResolution(ShadowResolution.Standard);
        manager.EnsureShadowMap2DResolution(ShadowResolution.High);
        device.Verify(
            c => c.CreateTextureArray(4096, 4096, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float),
            Times.Exactly(2),
            "changing the requested resolution must try High again"
        );
    }

    [Test]
    public void FailedPartial2DAllocation_DisposesTheNewArrayAndKeepsTheOldMap()
    {
        Mock<IGraphicsContext> device = LooseDevice(attachment: 4096, cube: 2048);
        using var manager = new ShadowManager(device.Object, Mock.Of<IShaderCompiler>());
        manager.Initialize();
        ITextureArray? standardArray = manager.ShadowMapArray;
        var newArray = new Mock<ITextureArray>();
        device
            .Setup(c => c.CreateTextureArray(4096, 4096, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float))
            .Returns(newArray.Object);
        device
            .Setup(c => c.CreateTexture2D(4096, 4096, TextureFormat.Depth32Float))
            .Throws(new InvalidOperationException("the device declined the shadow map texture"));

        manager.EnsureShadowMap2DResolution(ShadowResolution.High);

        Assert.Multiple(() =>
        {
            Assert.That(manager.ShadowMapSize2D, Is.EqualTo(2048));
            Assert.That(manager.ShadowMapArray, Is.SameAs(standardArray));
        });
        newArray.Verify(a => a.Dispose(), Times.Once, "the partially created array must be released");
    }

    [Test]
    public void FailedHighCubeAllocation_KeepsStandardMapsAndIsNotRetriedForTheSameRequest()
    {
        Mock<IGraphicsContext> device = LooseDevice(attachment: 4096, cube: 2048);
        using var manager = new ShadowManager(device.Object, Mock.Of<IShaderCompiler>());
        manager.Initialize();
        ITextureCubeArray? standardArray = manager.ShadowMapCubeArray;
        device
            .Setup(c => c.CreateTextureCubeArray(2048, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float))
            .Throws(new InvalidOperationException("the device declined"));

        manager.EnsureCubeResolution(ShadowResolution.High);

        Assert.Multiple(() =>
        {
            Assert.That(manager.CubeFaceSize, Is.EqualTo(1024));
            Assert.That(manager.ShadowMapCubeArray, Is.SameAs(standardArray));
        });

        manager.EnsureCubeResolution(ShadowResolution.High);
        device.Verify(
            c => c.CreateTextureCubeArray(2048, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float),
            Times.Once,
            "the same failed request must not be retried every frame"
        );

        manager.EnsureCubeResolution(ShadowResolution.Standard);
        manager.EnsureCubeResolution(ShadowResolution.High);
        device.Verify(
            c => c.CreateTextureCubeArray(2048, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float),
            Times.Exactly(2),
            "changing the requested resolution must try High again"
        );
    }
}
