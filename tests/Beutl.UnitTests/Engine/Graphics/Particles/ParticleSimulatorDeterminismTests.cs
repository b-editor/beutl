using Beutl.Animation;
using Beutl.Composition;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Transformation;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Particles;

[TestFixture]
public sealed class ParticleSimulatorDeterminismTests
{
    [TestCase(45, ParticlePreset.Near)]
    [TestCase(89, ParticlePreset.Near)]
    [TestCase(839, ParticlePreset.Near)]
    [TestCase(45, ParticlePreset.Far)]
    [TestCase(89, ParticlePreset.Far)]
    [TestCase(839, ParticlePreset.Far)]
    public void AbsoluteTimeSimulation_MatchesSequentialFrameEvaluation(int targetFrame, ParticlePreset preset)
    {
        const float frameRate = 30;
        var sequential = new ParticleSimulator();
        for (int frame = 0; frame <= targetFrame; frame++)
        {
            Simulate(sequential, frame / frameRate, preset);
        }

        var direct = new ParticleSimulator();
        Simulate(direct, targetFrame / frameRate, preset);

        Particle[] sequentialParticles = sequential.GetAliveParticles().ToArray();
        Particle[] directParticles = direct.GetAliveParticles().ToArray();
        Assert.That(
            sequentialParticles,
            Is.EqualTo(directParticles),
            "Particle state at an absolute timestamp must not depend on whether earlier export frames were evaluated."
        );
    }

    [TestCase(89, ParticlePreset.Near)]
    [TestCase(839, ParticlePreset.Near)]
    [TestCase(89, ParticlePreset.Far)]
    [TestCase(839, ParticlePreset.Far)]
    public void ResourceUpdate_AtExportTimestampMatchesColdSeek(int targetFrame, ParticlePreset preset)
    {
        const long frameRate = 30;
        var emitter = CreateEmitter(preset);
        using ParticleEmitter.Resource sequential = emitter.ToResource(new CompositionContext(MediaTime.Zero));
        for (int frame = 1; frame <= targetFrame; frame++)
        {
            var versionBumped = false;
            sequential.Reconcile(emitter, new CompositionContext(ExportTimestamp(frame, frameRate)), ref versionBumped);
        }

        using ParticleEmitter.Resource direct = emitter.ToResource(
            new CompositionContext(ExportTimestamp(targetFrame, frameRate))
        );
        Assert.That(
            sequential.GetAliveParticles().ToArray(),
            Is.EqualTo(direct.GetAliveParticles().ToArray()),
            "ParticleEmitter.Resource must preserve deterministic seek semantics at the exact export timestamp."
        );
    }

    [TestCase(30, false)]
    [TestCase(30, true)]
    [TestCase(60, false)]
    [TestCase(60, true)]
    public void AnimatedParameters_WithAnimatedTransformMatchColdSeek(int frameRate, bool animateTransform)
    {
        var emitter = CreateSyntheticEmitter();
        emitter.EmissionRate.SetKeyFrameAnimation(CreateAnimation(30, 90));
        emitter.Gravity.SetKeyFrameAnimation(CreateAnimation(0, 60));
        if (animateTransform)
        {
            var transform = new TranslateTransform();
            transform.X.SetKeyFrameAnimation(CreateAnimation(0, 200));
            emitter.Transform.Value = transform;
        }

        using var sequential = emitter.ToResource(new CompositionContext(MediaTime.Zero));
        for (int frame = 1; frame <= frameRate * 2; frame++)
        {
            bool versionBumped = false;
            sequential.Reconcile(emitter, new CompositionContext(ExportTimestamp(frame, frameRate)), ref versionBumped);
        }

        // Reuse the playback resource for backward and forward seeks, including cached steps.
        foreach (double seconds in new[] { 2, 0.75, 1.25 })
        {
            var context = new CompositionContext(MediaTime.FromSeconds(seconds));
            bool versionBumped = false;
            sequential.Reconcile(emitter, context, ref versionBumped);
            using var cold = emitter.ToResource(context);

            Assert.That(cold.GetAliveParticles().Length, Is.GreaterThan(0));
            Assert.That(
                sequential.GetAliveParticles().ToArray(),
                Is.EqualTo(cold.GetAliveParticles().ToArray()),
                $"Animated particle parameters at {seconds}s must not reuse checkpoints from earlier values."
            );
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ParameterAndBasePropertyEdits_AtSameTimeRebuildParticles(bool changeTransform)
    {
        var emitter = CreateSyntheticEmitter();
        var transform = new TranslateTransform();
        emitter.Transform.Value = transform;
        var context = new CompositionContext(MediaTime.FromSeconds(1));
        using var resource = emitter.ToResource(context);
        var before = resource.GetAliveParticles().ToArray();
        int version = resource.Version;

        if (changeTransform)
            transform.X.Value = 100;
        else
            emitter.Opacity.Value = 50;

        emitter.EmissionRate.Value = 90;
        emitter.Gravity.Value = 60;
        bool versionBumped = false;
        resource.Reconcile(emitter, context, ref versionBumped);
        using var cold = emitter.ToResource(context);

        Assert.Multiple(() =>
        {
            Assert.That(
                resource.Version,
                Is.EqualTo(version + 1),
                "One reconcile pass must only bump the version once."
            );
            Assert.That(resource.GetAliveParticles().ToArray(), Is.Not.EqualTo(before));
            Assert.That(resource.GetAliveParticles().ToArray(), Is.EqualTo(cold.GetAliveParticles().ToArray()));
        });

        version = resource.Version;
        versionBumped = false;
        resource.Reconcile(emitter, context, ref versionBumped);
        Assert.That(resource.Version, Is.EqualTo(version), "An unchanged frame must keep its render version.");
    }

    [TestCase(89, ParticlePreset.Near)]
    [TestCase(839, ParticlePreset.Near)]
    [TestCase(89, ParticlePreset.Far)]
    [TestCase(839, ParticlePreset.Far)]
    public void RoundedStillTimestamp_MatchesExportFrame(int targetFrame, ParticlePreset preset)
    {
        const long frameRate = 30;
        float exportTime = (float)ExportTimestamp(targetFrame, frameRate).ToSeconds();
        float stillTime = (float)Math.Round(targetFrame / (double)frameRate, 4);

        var export = new ParticleSimulator();
        Simulate(export, exportTime, preset);
        var still = new ParticleSimulator();
        Simulate(still, stillTime, preset);

        Assert.That(
            still.GetAliveParticles().ToArray(),
            Is.EqualTo(export.GetAliveParticles().ToArray()),
            "A decimal timestamp naming the same 30 fps frame must not introduce a query-specific partial simulation step."
        );
    }

    // 60 fps carries the full ten-minute horizon; the 30 fps arm stops after three minutes (still
    // several checkpoint-eviction cycles) to keep the default suite lean.
    [TestCase(30, 180)]
    [TestCase(60, 600)]
    public void SyntheticEmitter_SequentialAndColdSeekStatesMatchThroughTenMinutes(int frameRate, int maxAge)
    {
        int[] ages = [.. new[] { 1, 3, 10, 60, 300, 600 }.Where(age => age <= maxAge)];
        ParticleEmitter emitter = CreateSyntheticEmitter();
        using ParticleEmitter.Resource sequential = emitter.ToResource(new CompositionContext(MediaTime.Zero));
        int previousFrame = 0;

        foreach (int age in ages)
        {
            int targetFrame = age * frameRate;
            for (int frame = previousFrame + 1; frame <= targetFrame; frame++)
            {
                var versionBumped = false;
                sequential.Reconcile(
                    emitter,
                    new CompositionContext(ExportTimestamp(frame, frameRate)),
                    ref versionBumped
                );
            }

            using ParticleEmitter.Resource cold = emitter.ToResource(
                new CompositionContext(MediaTime.FromSeconds(age))
            );
            Assert.That(
                sequential.GetAliveParticles().ToArray(),
                Is.EqualTo(cold.GetAliveParticles().ToArray()),
                $"Particle state at age {age}s and {frameRate} fps must be independent of evaluation history."
            );
            previousFrame = targetFrame;
        }
    }

    private static void Simulate(ParticleSimulator simulator, float time, ParticlePreset preset)
    {
        ParticleSettings settings = ParticleEmitter.Resource.CreateSettings(
            CreateEmitter(preset),
            new CompositionContext(MediaTime.Zero)
        );
        simulator.Simulate(time, in settings);
    }

    private static ParticleEmitter CreateEmitter(ParticlePreset preset)
    {
        bool near = preset == ParticlePreset.Near;
        return new ParticleEmitter
        {
            Seed = { Value = near ? 9203 : 4711 },
            EmitterShape = { Value = EmitterShape.Box },
            EmitterWidth = { Value = near ? 2200 : 2400 },
            EmitterHeight = { Value = near ? 1200 : 1300 },
            MaxParticles = { Value = near ? 600 : 420 },
            EmissionRate = { Value = near ? 44 : 20 },
            Lifetime = { Value = near ? 6 : 9 },
            LifetimeRandom = { Value = near ? 3 : 4 },
            Speed = { Value = near ? 34 : 16 },
            SpeedRandom = { Value = near ? 22 : 10 },
            Direction = { Value = near ? 176 : 178 },
            Spread = { Value = near ? 16 : 22 },
            Gravity = { Value = near ? -4 : 0 },
            AirResistance = { Value = near ? 0.1f : 0.2f },
            TurbulenceStrength = { Value = near ? 14 : 6 },
            TurbulenceScale = { Value = near ? 0.0026f : 0.0016f },
            TurbulenceSpeed = { Value = near ? 0.4f : 0.25f },
            ParticleSize = { Value = near ? 2.2f : 9 },
            SizeRandom = { Value = near ? 2.4f : 5 },
            ParticleColor = { Value = near ? new Color(255, 178, 193, 210) : new Color(255, 132, 161, 194) },
            ParticleOpacity = { Value = 9 },
            EndSizeMultiplier = { Value = near ? 0.6f : 1.2f },
            EndOpacityMultiplier = { Value = 0 },
        };
    }

    private static ParticleEmitter CreateSyntheticEmitter()
    {
        return new ParticleEmitter
        {
            Seed = { Value = 12345 },
            EmitterShape = { Value = EmitterShape.Box },
            EmitterWidth = { Value = 320 },
            EmitterHeight = { Value = 180 },
            MaxParticles = { Value = 64 },
            EmissionRate = { Value = 120 },
            Lifetime = { Value = 2 },
            LifetimeRandom = { Value = 1 },
            Speed = { Value = 48 },
            SpeedRandom = { Value = 18 },
            Direction = { Value = 90 },
            Spread = { Value = 70 },
            Gravity = { Value = 12 },
            AirResistance = { Value = 0.08f },
            TurbulenceStrength = { Value = 16 },
            TurbulenceScale = { Value = 0.01f },
            TurbulenceSpeed = { Value = 0.5f },
            ParticleSize = { Value = 4 },
            SizeRandom = { Value = 2 },
            ParticleColor = { Value = Colors.White },
            ParticleOpacity = { Value = 100 },
            InitialRotationRandom = { Value = 180 },
            AngularVelocity = { Value = 24 },
            EndSizeMultiplier = { Value = 0.25f },
            EndOpacityMultiplier = { Value = 0 },
            EndColor = { Value = Colors.Transparent },
            UseEndColor = { Value = true },
        };
    }

    private static MediaTime ExportTimestamp(long frame, long frameRate) =>
        MediaTime.FromTimeSpan(TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / frameRate));

    private static KeyFrameAnimation<float> CreateAnimation(float start, float end)
    {
        return new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = start } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = end } },
            },
        };
    }

    public enum ParticlePreset
    {
        Near,
        Far,
    }
}
