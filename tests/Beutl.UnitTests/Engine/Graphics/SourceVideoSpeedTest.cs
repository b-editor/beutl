using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public class SourceVideoSpeedTest
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private VideoSource? _videoSource;
    private SourceVideo? _sourceVideo;
    private SourceVideo.Resource? _sourceVideoResource;

    [SetUp]
    public void SetUp()
    {
        // 30fps、300フレーム（10秒）のテストビデオを作成
        var videoPath = TestMediaHelper.CreateTestVideoFile(100, 100, new Rational(30, 1), 300);

        _videoSource = new VideoSource();
        _videoSource.ReadFrom(new Uri(videoPath));

        _sourceVideo = new SourceVideo();
        _sourceVideo.Source.Value = _videoSource;
        _sourceVideo.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10));
    }

    [TearDown]
    public void TearDown()
    {
        _sourceVideoResource?.Dispose();
        _sourceVideoResource = null;
        _videoSource = null;
        _sourceVideo = null;
    }

    // 静的な速度では、映像時刻 = 再生時刻 × 速度 / 100
    [TestCase(100f, 1.0, 1.0, TestName = "CalculateVideoTime_WithStaticSpeed100_ShouldReturnSameTime")]
    [TestCase(200f, 1.0, 2.0, TestName = "CalculateVideoTime_WithStaticSpeed200_ShouldReturnDoubleTime")]
    [TestCase(50f, 2.0, 1.0, TestName = "CalculateVideoTime_WithStaticSpeed50_ShouldReturnHalfTime")]
    public void CalculateVideoTime_WithStaticSpeed(float speed, double seconds, double expectedSeconds)
    {
        _sourceVideo!.Speed.Value = speed;

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(seconds));

        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(expectedSeconds).Within(0.1));
    }

    [Test]
    public void CalculateVideoTime_WithLinearSpeedAnimation_ShouldInterpolateSmoothly()
    {
        // Arrange: 0秒で速度100、2秒で速度200の線形アニメーション
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 200f }, KeyTime = { Value = MediaTime.FromSeconds(2) } }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(1));

        // Assert: ∫₀¹(100 + 50t)dt = 125 % なので 1.25 秒
        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(1.25).Within(0.1));
    }

    [Test]
    public void CalculateVideoTime_WithLinearSpeedAnimation_AtMidpoint_ShouldInterpolateCorrectly()
    {
        // Arrange: 0秒で速度100、4秒で速度300の線形アニメーション
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 300f }, KeyTime = { Value = MediaTime.FromSeconds(4) } }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(2));

        // Assert: 0-2秒の積分
        // 速度関数: s(t) = 100 + 50t (線形)
        // 積分: ∫s(t)dt from 0 to 2 = [100t + 25t²] from 0 to 2 = 200 + 100 = 300% → 3秒
        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(3.0).Within(0.2));
    }

    // 一定の速度のアニメーションでも、映像時刻 = 再生時刻 × 速度 / 100
    [TestCase(
        150f,
        true,
        2000.0,
        3000.0,
        100.0,
        TestName = "CalculateVideoTime_WithConstantSpeedAnimation_ShouldMatchStaticSpeed"
    )]
    [TestCase(
        200f,
        false,
        1000.0,
        2000.0,
        100.0,
        TestName = "CalculateVideoTime_WithSingleKeyframe_ShouldUseKeyframeValue"
    )]
    [TestCase(200f, false, 1.0, 2.0, 0.5, TestName = "CalculateVideoTime_WithVerySmallTimeSpan_ShouldHandleCorrectly")]
    [TestCase(5f, false, 2000.0, 100.0, 20.0, TestName = "CalculateVideoTime_WithVerySlowSpeed_ShouldHandleCorrectly")]
    public void CalculateVideoTime_WithConstantSpeedAnimation(
        float speed,
        bool keepUntilTheEnd,
        double milliseconds,
        double expectedMilliseconds,
        double tolerance
    )
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = speed }, KeyTime = { Value = MediaTime.Zero } }
        );
        if (keepUntilTheEnd)
            animation.KeyFrames.Add(
                new KeyFrame<float> { Value = { Value = speed }, KeyTime = { Value = MediaTime.FromSeconds(10) } }
            );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(milliseconds / 1000d));

        Assert.That(resource.RequestedPosition.ToSeconds() * 1000, Is.EqualTo(expectedMilliseconds).Within(tolerance));
    }

    [Test]
    public void CalculateVideoTime_CacheShouldBeInvalidated_WhenAnimationChanges()
    {
        // Arrange: 最初のアニメーション（速度200）
        var animation1 = new KeyFrameAnimation<float>();
        animation1.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 200f }, KeyTime = { Value = MediaTime.Zero } }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation1);

        var firstPosition = EvaluateAt(MediaTime.FromSeconds(1)).RequestedPosition;

        // Act: アニメーションを変更（速度100）
        var animation2 = new KeyFrameAnimation<float>();
        animation2.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } }
        );
        _sourceVideo.Speed.SetKeyFrameAnimation(animation2);

        // 同じ時点で再度更新
        var secondPosition = ReconcileAt(MediaTime.FromSeconds(1)).RequestedPosition;

        // Assert: アニメーション変更後は異なる値になるべき
        Assert.That(firstPosition.ToSeconds(), Is.EqualTo(2.0).Within(0.1)); // 速度200
        Assert.That(secondPosition.ToSeconds(), Is.EqualTo(1.0).Within(0.1)); // 速度100
    }

    [Test]
    public void CalculateVideoTime_SequentialUpdates_FollowTheIntegratedSpeed()
    {
        // Arrange: 線形アニメーション
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 200f }, KeyTime = { Value = MediaTime.FromSeconds(10) } }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        _sourceVideoResource = (SourceVideo.Resource)
            _sourceVideo.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });

        // 連続した時間での更新: ∫₀ᵗ(1 + τ/10)dτ = t + t²/20
        for (int t = 0; t <= 5; t++)
        {
            Assert.That(
                ReconcileAt(MediaTime.FromSeconds(t)).RequestedPosition.ToSeconds(),
                Is.EqualTo(t + t * t / 20.0).Within(1.0 / 60),
                $"Position at {t}s"
            );
        }
    }

    [Test]
    public void CalculateOriginalTime_WithStaticSpeed_ShouldCalculateCorrectly()
    {
        _sourceVideo!.Speed.Value = 200f;
        SourceVideo.Resource resource = EvaluateAt(MediaTime.Zero);

        var originalTime = _sourceVideo.CalculateOriginalTime(resource);

        // Assert: 10秒の動画を2倍速で再生すると、元の時間は5秒
        Assert.That(originalTime, Is.Not.Null);
        Assert.That(originalTime!.Value.ToSeconds(), Is.EqualTo(5.0).Within(0.5));
    }

    [Test]
    public void CalculateOriginalTime_WithAnimatedSpeed_ShouldCalculateUsingBinarySearch()
    {
        // Arrange: 線形アニメーション
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 200f }, KeyTime = { Value = MediaTime.FromSeconds(10) } }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.Zero);

        var originalTime = _sourceVideo.CalculateOriginalTime(resource);

        // Assert: T + T²/20 = 10 を解いた T = √300 - 10 ≈ 7.32 秒（二分探索は 1/60 秒の精度）
        Assert.That(originalTime, Is.Not.Null);
        Assert.That(originalTime!.Value.ToSeconds(), Is.EqualTo(Math.Sqrt(300) - 10).Within(1.0 / 60));
    }

    [Test]
    public void CalculateVideoTime_OffsetElement_UseGlobalClockTrue_ShouldStartFromElementZero()
    {
        // Arrange: 要素を 5s 開始、UseGlobalClock=true で speed=100% 一定。
        // 期待: 要素ローカル 1s 時点でビデオ時刻も 1s になること (要素開始前の積分は引かれる)。
        _sourceVideo!.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.FromSeconds(15) } }
        );
        _sourceVideo.Speed.SetKeyFrameAnimation(animation);

        // グローバル 6s = 要素ローカル 1s
        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(6));

        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(1.0).Within(0.1));
    }

    [Test]
    public void CalculateVideoTime_OffsetElement_UseGlobalClockTrue_WithVariableSpeed_ShouldAccumulateFromElementStart()
    {
        // Arrange: 要素を 5s 開始、UseGlobalClock=true。
        // 速度は global 0s..15s で 100% → 200% に線形補間。
        // s(t) = 100 + (100/15)*t [%] を要素開始 (5s) ～ 要素ローカル 1s (=global 6s) で積分。
        _sourceVideo!.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f }, KeyTime = { Value = MediaTime.Zero } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { Value = { Value = 200f }, KeyTime = { Value = MediaTime.FromSeconds(15) } }
        );
        _sourceVideo.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(6));

        // 解析解: ∫_{5}^{6} (1 + t/15) dt = [t + t²/30]_{5}^{6}
        // = (6 + 36/30) - (5 + 25/30) = 1 + 11/30 ≒ 1.3667 s
        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(1.3667).Within(0.05));
    }

    [TestCase(true, 200f, 5.0)]
    [TestCase(true, 50f, 20.0)]
    [TestCase(false, 200f, 10.0)]
    public void TryGetOriginalDuration_WithOffsetClip_ReachesTheSourceEnd(
        bool useGlobalClock,
        float speedAfterStart,
        double expectedDuration
    )
    {
        MediaTime start = MediaTime.FromSeconds(10);
        _sourceVideo!.TimeRange.Value = new TimeRange(start, MediaTime.FromSeconds(30));
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = start },
                Value = { Value = speedAfterStart },
                Easing = { Value = new HoldEasing() },
            }
        );
        _sourceVideo.Speed.SetKeyFrameAnimation(animation);

        Assert.That(_sourceVideo.TryGetOriginalDuration(out MediaTime duration, _decoders), Is.True);
        SourceVideo.Resource resource = EvaluateAt(start + duration);
        TestContext.Out.WriteLine(
            $"Fitted duration: {duration.ToSeconds():F6}s; playback endpoint: {resource.RequestedPosition.ToSeconds():F6}s"
        );

        Assert.Multiple(() =>
        {
            Assert.That(duration.ToSeconds(), Is.EqualTo(expectedDuration).Within(1.0 / 30));
            Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(10.0).Within(1.0 / 60));
        });
    }

    [Test]
    public void CalculateOriginalTime_WithVerySlowSpeed_ShouldExpandUpperBound()
    {
        // Arrange: 非常に遅い速度（5%）でのテスト - 上限拡大が必要
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 5f }, KeyTime = { Value = MediaTime.Zero } });
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);

        SourceVideo.Resource resource = EvaluateAt(MediaTime.Zero);

        var originalTime = _sourceVideo.CalculateOriginalTime(resource);

        // Assert: 10秒の動画を5%速度で再生すると、元の時間は200秒
        Assert.That(originalTime, Is.Not.Null);
        Assert.That(originalTime!.Value.ToSeconds(), Is.EqualTo(200.0).Within(5.0));
    }

    [Test]
    public void Reconcile_ReusesResourceAndMapsAnInsertedSpeedKey()
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100f } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(6) },
                Value = { Value = 100f },
                Easing = { Value = new HoldEasing() },
            }
        );
        _sourceVideo!.Speed.SetKeyFrameAnimation(animation);
        MediaTime time = MediaTime.FromSeconds(3.5);
        SourceVideo.Resource resource = EvaluateAt(time);
        Assert.That(resource.RequestedPosition, Is.EqualTo(time));

        animation.KeyFrames.Insert(
            1,
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(2) },
                Value = { Value = 300f },
                Easing = { Value = new HoldEasing() },
            }
        );
        ReconcileAt(time);

        Assert.That(resource.RequestedPosition.ToSeconds(), Is.EqualTo(6.5).Within(1e-8));
    }

    // A loop wrapped only the position the speed gives, but the frame is read OffsetPosition later, so the last
    // OffsetPosition of each loop read past the end of the source and drew nothing (#3607).
    [Test]
    public void Loop_WithOffset_WrapsThePositionTheFrameIsReadAt()
    {
        _sourceVideo!.IsLoop.Value = true;
        _sourceVideo.OffsetPosition.Value = MediaTime.FromSeconds(1);
        _sourceVideo.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(30));

        SourceVideo.Resource resource = EvaluateAt(MediaTime.FromSeconds(9.5));

        Assert.That((resource.RequestedPosition + resource.OffsetPosition).ToSeconds(), Is.EqualTo(0.5).Within(1e-6));
    }

    // リソースを作り、time の時点で更新する
    private SourceVideo.Resource EvaluateAt(MediaTime time)
    {
        _sourceVideoResource = (SourceVideo.Resource)
            _sourceVideo!.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        return ReconcileAt(time);
    }

    private SourceVideo.Resource ReconcileAt(MediaTime time)
    {
        var versionBumped = false;
        _sourceVideoResource!.Reconcile(
            _sourceVideo!,
            new CompositionContext(time) { Decoders = _decoders },
            ref versionBumped
        );
        return _sourceVideoResource;
    }
}
