using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Services;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Rendering;

// What an agent can do with the sound design workflow it is taught, tried through apply_edit and the measurement tools.
[TestFixture]
public sealed class SoundDesignSkillTests
{
    private const int SampleRate = 48000;
    private const double MusicLevelDb = -12;
    private const double DuckingReductionDb = 8;

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
        _decoders.Register(new WaveDecoderInfo());
    }

    [Test]
    public async Task Ducking_through_apply_edit_lowers_music_by_the_set_reduction_and_recovers_after_release()
    {
        string musicPath = Path.Combine(_directory, "music.wav");
        string voicePath = Path.Combine(_directory, "voice.wav");
        WriteTone(musicPath, seconds: 4, levelDb: MusicLevelDb, frequency: 1000);
        WriteTone(voicePath, seconds: 1, levelDb: -12, frequency: 1000);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        EditTools edit = new(manager);
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);

        // Add the two elements and then the two layer entries without Ids, as the skill tells an agent.
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Music bed", "Music", 0, 4, zIndex: 1, musicPath),
                    NewSoundElement("Voice", "Voice", 1, 1, zIndex: 0, voicePath)
                ),
            }
        );
        ToolResult<ApplyEditResponse> layerApply = edit.ApplyEdit(
            patch: new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Voice", [nameof(TimelineLayer.ZIndex)] = 0 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Music", [nameof(TimelineLayer.ZIndex)] = 1 }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );
        Assert.That(layerApply.IsSuccess, Is.True, layerApply.Error?.Message);

        JsonObject document = session.Documents.Read(session.Root);
        Guid voiceLayerId = LayerId(document, "Voice");
        JsonObject musicElement = FindElement(document, "Music bed");
        JsonObject musicSound = FindObject(musicElement, "Music");
        Assert.Multiple(() =>
        {
            Assert.That(LayerId(document, "Music"), Is.Not.EqualTo(voiceLayerId));
            Assert.That(layerApply.Value!.CreatedIds, Is.Empty, "new layers without Ids are read from read_document");
        });

        Apply(edit, AddDuckingPatch(musicElement, musicSound, voiceLayerId, DuckingReductionDb));

        var effect = (AudioEffectGroup)
            ((SourceSound)scene.Children.Single(e => e.Name.Value == "Music bed").Objects.Single()).Effect.Value!;
        var ducking = effect.Children.OfType<DuckingEffect>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(ducking.SourceLayers.Select(source => source.Id), Is.EqualTo(new[] { voiceLayerId }));
            Assert.That(ducking.Reduction.Value, Is.EqualTo((float)DuckingReductionDb));
        });

        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(
                sections:
                [
                    new AudioLoudnessSectionInput("before", 0.2, 0.8),
                    new AudioLoudnessSectionInput("voice", 1.2, 1.8),
                    new AudioLoudnessSectionInput("released", 2.6, 3.2),
                ]
            )
        );
        double duckedMusicDb = MusicLevelDb - DuckingReductionDb;
        double expectedVoiceSectionDb = 20 * Math.Log10(Math.Pow(10, -12 / 20.0) + Math.Pow(10, duckedMusicDb / 20.0));
        AudioLoudnessSectionReadings Section(string name) => measured.Sections!.Single(section => section.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(Section("before").Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb).Within(0.15));
            Assert.That(Section("voice").Readings.SamplePeakDbfs, Is.EqualTo(expectedVoiceSectionDb).Within(0.15));
            Assert.That(Section("released").Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb).Within(0.15));
        });
    }

    [Test]
    public async Task Only_the_first_layer_entry_of_a_row_ducks_and_other_effects_stay()
    {
        string musicPath = Path.Combine(_directory, "music.wav");
        string voicePath = Path.Combine(_directory, "voice.wav");
        WriteTone(musicPath, seconds: 4, levelDb: MusicLevelDb, frequency: 1000);
        WriteTone(voicePath, seconds: 1, levelDb: -12, frequency: 1000);
        Scene scene = CreateScene(seconds: 4);
        var existing = new TimelineLayer { ZIndex = { Value = 0 }, Name = { Value = "Narration" } };
        scene.Layers.Add(existing);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        EditTools edit = new(manager);
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Music bed", "Music", 0, 4, zIndex: 1, musicPath),
                    NewSoundElement("Voice", "Voice", 1, 1, zIndex: 0, voicePath)
                ),
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.ZIndex)] = 0, [nameof(TimelineLayer.Name)] = "Second" }
                ),
            }
        );
        var sound = (SourceSound)scene.Children.Single(e => e.Name.Value == "Music bed").Objects.Single();
        var fade = new FadeEffect();
        ((AudioEffectGroup)sound.Effect.Value!).Children.Add(fade);

        async Task<float> VoiceSectionPeakAsync(Guid layerId)
        {
            JsonObject document = session.Documents.Read(session.Root);
            JsonObject element = FindElement(document, "Music bed");
            JsonObject music = FindObject(element, "Music");
            var group = (AudioEffectGroup)sound.Effect.Value!;
            foreach (DuckingEffect old in group.Children.OfType<DuckingEffect>().ToArray())
                group.Children.Remove(old);
            Apply(
                edit,
                PatchObject(
                    element,
                    music,
                    new JsonObject
                    {
                        [nameof(Sound.Effect)] = new JsonObject
                        {
                            [nameof(CoreObject.Id)] = group.Id.Value.ToString(),
                            [nameof(AudioEffectGroup.Children)] = new JsonArray(
                                new JsonObject
                                {
                                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(DuckingEffect)),
                                    [nameof(DuckingEffect.SourceLayers)] = new JsonArray(layerId.ToString()),
                                    [nameof(DuckingEffect.Reduction)] = DuckingReductionDb,
                                }
                            ),
                        },
                    }
                )
            );
            Assert.That(group.Children, Has.Count.EqualTo(2).And.Contain(fade));
            MeasureAudioLoudnessResponse measured = Read(
                await render.MeasureAudioLoudness(sections: [new AudioLoudnessSectionInput("voice", 1.4, 1.8)])
            );
            return (float)measured.Sections!.Single().Readings.SamplePeakDbfs!;
        }

        double Sum(double musicDb) => 20 * Math.Log10(Math.Pow(10, -12 / 20.0) + Math.Pow(10, musicDb / 20.0));
        Guid second = scene.Layers.Single(layer => layer.Name.Value == "Second").Id.Value;
        Assert.That(await VoiceSectionPeakAsync(second), Is.EqualTo(Sum(MusicLevelDb)).Within(0.15));
        Assert.That(
            await VoiceSectionPeakAsync(existing.Id.Value),
            Is.EqualTo(Sum(MusicLevelDb - DuckingReductionDb)).Within(0.15)
        );
    }

    [Test]
    public async Task An_id_that_is_not_a_layer_is_ignored_and_ducks_nothing()
    {
        string musicPath = Path.Combine(_directory, "music.wav");
        string voicePath = Path.Combine(_directory, "voice.wav");
        WriteTone(musicPath, seconds: 4, levelDb: MusicLevelDb, frequency: 1000);
        WriteTone(voicePath, seconds: 1, levelDb: -12, frequency: 1000);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        EditTools edit = new(manager);
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Music bed", "Music", 0, 4, zIndex: 1, musicPath),
                    NewSoundElement("Voice", "Voice", 1, 1, zIndex: 0, voicePath)
                ),
            }
        );
        ToolResult<ApplyEditResponse> layerApply = edit.ApplyEdit(
            patch: new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Voice", [nameof(TimelineLayer.ZIndex)] = 0 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Music", [nameof(TimelineLayer.ZIndex)] = 1 }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );
        Assert.That(layerApply.IsSuccess, Is.True, layerApply.Error?.Message);
        JsonObject document = session.Documents.Read(session.Root);
        JsonObject musicElement = FindElement(document, "Music bed");
        JsonObject musicSound = FindObject(musicElement, "Music");

        Apply(edit, AddDuckingPatch(musicElement, musicSound, Guid.NewGuid(), DuckingReductionDb));

        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(sections: [new AudioLoudnessSectionInput("voice", 1.2, 1.8)])
        );
        double expectedUnducked = 20 * Math.Log10(2 * Math.Pow(10, -12 / 20.0));
        Assert.That(measured.Sections!.Single().Readings.SamplePeakDbfs, Is.EqualTo(expectedUnducked).Within(0.15));
    }

    [Test]
    public void A_layer_with_only_default_attributes_survives_save_and_reopen()
    {
        string root = TestWorkspace.CreateDirectory();
        string projectPath = Path.Combine(root, "layers.bep");
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                projectPath,
                1920,
                1080,
                new Rational(30),
                TimeSpan.FromSeconds(4),
                SampleRate: SampleRate,
                Name: "layers"
            )
        );
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        EditTools edit = new(manager);

        Apply(
            edit,
            new JsonObject { ["Layers"] = new JsonArray(new JsonObject { [nameof(TimelineLayer.ZIndex)] = 2 }) }
        );
        TimelineLayer layer = session.Scene.Layers.Single();
        Guid id = layer.Id.Value;
        Assert.Multiple(() =>
        {
            Assert.That(id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(layer.ZIndex.Value, Is.EqualTo(2));
            Assert.That(layer.Name.Value, Is.Empty);
            Assert.That(layer.IsLocked.Value, Is.False);
            Assert.That(layer.IsAudioMuted.Value, Is.False);
            Assert.That(layer.IsVideoMuted.Value, Is.False);
            Assert.That(layer.IsSolo.Value, Is.False);
        });

        session.Save(skipConflictCheck: true);
        using var reloadedSource = new FileSessionSource(TestFonts.Manager);
        FileEditingSession reloaded = reloadedSource.OpenProject(projectPath);
        TimelineLayer reloadedLayer = reloaded.Scene.Layers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(reloadedLayer.Id.Value, Is.EqualTo(id));
            Assert.That(reloadedLayer.ZIndex.Value, Is.EqualTo(2));
        });
    }

    [Test]
    public void Ducking_effect_schema_tells_an_agent_that_source_layers_are_layer_ids()
    {
        using LibraryService library = TypeRegistration.CreateLibraryService();
        var query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(library), TestFonts.Manager);

        CapabilitySchema schema = query.GetSchema(type: nameof(DuckingEffect)).Value!;
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(DuckingEffect).FullName);
        PropertyDescriptor sourceLayers = descriptor.Properties.Single(property =>
            property.Name == nameof(DuckingEffect.SourceLayers)
        );

        Assert.That(
            sourceLayers.UsageHint,
            Does.Contain("TimelineLayer")
                .And.Contain("Layers")
                .And.Contain("ZIndex")
                .And.Contain("read_document")
                .And.Contain("first one per ZIndex")
                .And.Contain("ignored")
        );
    }

    [Test]
    public async Task Rhythm_analysis_reports_hits_on_the_hop_grid_and_a_whoosh_onset_not_its_peak()
    {
        using var session = new AgentToolkitTestSession(CreateScene(seconds: 4));
        RenderTools render = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);
        string hitPath = Path.Combine(_directory, "hit.wav");
        WriteHit(hitPath, seconds: 0.3, hitTime: 0.15, hitDuration: 0.004, levelDb: -6);
        string longHitPath = Path.Combine(_directory, "long-hit.wav");
        WriteHit(longHitPath, seconds: 2, hitTime: 0.75, hitDuration: 0.004, levelDb: -6);
        double hop = 512.0 / SampleRate;

        AnalyzeAudioRhythmResponse shortRhythm = Read(await render.AnalyzeAudioRhythm(hitPath));
        AnalyzeAudioRhythmResponse longRhythm = Read(await render.AnalyzeAudioRhythm(longHitPath));
        Assert.Multiple(() =>
        {
            Assert.That(shortRhythm.StrongOnsetTimesSeconds, Has.Count.EqualTo(1));
            Assert.That(shortRhythm.StrongOnsetTimesSeconds[0], Is.EqualTo(0.15).Within(hop));
            Assert.That(
                shortRhythm.StrongOnsetTimesSeconds[0] / hop,
                Is.EqualTo(Math.Round(shortRhythm.StrongOnsetTimesSeconds[0] / hop)).Within(0.01)
            );
            Assert.That(longRhythm.StrongOnsetTimesSeconds, Has.Count.EqualTo(1));
            Assert.That(longRhythm.StrongOnsetTimesSeconds[0], Is.EqualTo(0.75).Within(hop));
            Assert.That(
                longRhythm.StrongOnsetTimesSeconds[0] / hop,
                Is.EqualTo(Math.Round(longRhythm.StrongOnsetTimesSeconds[0] / hop)).Within(0.01)
            );
            Assert.That(shortRhythm.EstimatedBpm, Is.Zero);
            Assert.That(longRhythm.EstimatedBpm, Is.Zero);
        });

        string whooshPath = Path.Combine(_directory, "whoosh.wav");
        const double PeakTime = 0.8;
        WriteWhoosh(
            whooshPath,
            seconds: 1.5,
            startSeconds: 0.2,
            peakSeconds: PeakTime,
            endSeconds: 1.3,
            peakLevelDb: -6
        );
        AnalyzeAudioRhythmResponse whooshRhythm = Read(await render.AnalyzeAudioRhythm(whooshPath));
        double nearestOnset = whooshRhythm.StrongOnsetTimesSeconds.OrderBy(time => Math.Abs(time - PeakTime)).First();
        Assert.That(nearestOnset, Is.Not.EqualTo(PeakTime).Within(0.005), "the onset is not the peak time");

        AudioLoudnessSectionInput[] scan =
        [
            .. Enumerable
                .Range(0, 300)
                .Select(index => new AudioLoudnessSectionInput(
                    $"{index * 0.005:0.000}",
                    index * 0.005,
                    (index + 1) * 0.005
                )),
        ];
        MeasureAudioLoudnessResponse sections = Read(
            await render.MeasureAudioLoudness(path: whooshPath, sections: scan)
        );
        AudioLoudnessSectionReadings loudest = sections
            .Sections!.OrderByDescending(section => section.Readings.SamplePeakDbfs ?? double.NegativeInfinity)
            .First();
        double loudestMid = (loudest.StartSeconds + loudest.EndSeconds) / 2;
        Assert.That(Math.Abs(loudestMid - PeakTime), Is.LessThanOrEqualTo(0.03));
    }

    [Test]
    public async Task Placement_formula_lands_a_hit_within_five_milliseconds_with_speed_and_offset()
    {
        string hitPath = Path.Combine(_directory, "hit.wav");
        const double FileTime = 1.2;
        const double HitDuration = 0.004;
        WriteHit(hitPath, seconds: 2, hitTime: FileTime, hitDuration: HitDuration, levelDb: -6);
        const double WantedTime = 2.0;
        const double Offset = 0.2;
        const double Speed = 80;
        double start = WantedTime - (FileTime - Offset) / (Speed / 100);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        EditTools edit = new(manager);

        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement(
                        "Sharp hit",
                        "Hit",
                        start,
                        length: 1.6,
                        zIndex: 0,
                        hitPath,
                        new JsonObject
                        {
                            [nameof(Sound.OffsetPosition)] = TimeString(Offset),
                            [nameof(Sound.Speed)] = (float)Speed,
                        }
                    )
                ),
            }
        );

        double scaledDuration = HitDuration / (Speed / 100);
        AudioLoudnessSectionInput[] sections =
        [
            new("before", WantedTime - 0.005 - 0.020, WantedTime - 0.005),
            new("hit", WantedTime - 0.005, WantedTime + scaledDuration + 0.005),
            new("after", WantedTime + scaledDuration + 0.005, WantedTime + scaledDuration + 0.025),
        ];
        MeasureAudioLoudnessResponse measured = Read(await render.MeasureAudioLoudness(sections: sections));
        AudioLoudnessSectionReadings Section(string name) => measured.Sections!.Single(section => section.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(start, Is.EqualTo(0.75).Within(1e-9));
            Assert.That(Section("before").Readings.SamplePeakDbfs, Is.Null.Or.LessThan(-50));
            Assert.That(Section("hit").Readings.SamplePeakDbfs, Is.GreaterThan(-12));
            Assert.That(Section("after").Readings.SamplePeakDbfs, Is.Null.Or.LessThan(-50));
        });
    }

    [Test]
    public async Task A_negative_start_moves_to_zero_by_raising_the_offset()
    {
        string hitPath = Path.Combine(_directory, "hit.wav");
        const double FileTime = 0.8;
        const double HitDuration = 0.004;
        WriteHit(hitPath, seconds: 1.2, hitTime: FileTime, hitDuration: HitDuration, levelDb: -6);
        const double WantedTime = 0.1;
        const double Speed = 100;
        double naiveStart = WantedTime - (FileTime - 0.0) / (Speed / 100);
        double offset = FileTime - WantedTime * (Speed / 100);
        Scene scene = CreateScene(seconds: 2);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        EditTools edit = new(manager);

        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement(
                        "Scene-start hit",
                        "Hit",
                        0,
                        length: 1.2,
                        zIndex: 0,
                        hitPath,
                        new JsonObject
                        {
                            [nameof(Sound.OffsetPosition)] = TimeString(offset),
                            [nameof(Sound.Speed)] = (float)Speed,
                        }
                    )
                ),
            }
        );

        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(
                sections:
                [
                    new AudioLoudnessSectionInput("before", WantedTime - 0.025, WantedTime - 0.005),
                    new AudioLoudnessSectionInput("hit", WantedTime - 0.005, WantedTime + HitDuration + 0.005),
                    new AudioLoudnessSectionInput(
                        "after",
                        WantedTime + HitDuration + 0.005,
                        WantedTime + HitDuration + 0.025
                    ),
                ]
            )
        );
        AudioLoudnessSectionReadings Section(string name) => measured.Sections!.Single(section => section.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(naiveStart, Is.LessThan(0));
            Assert.That(offset, Is.EqualTo(0.7).Within(1e-9));
            Assert.That(Section("before").Readings.SamplePeakDbfs, Is.Null.Or.LessThan(-50));
            Assert.That(Section("hit").Readings.SamplePeakDbfs, Is.GreaterThan(-12));
            Assert.That(Section("after").Readings.SamplePeakDbfs, Is.Null.Or.LessThan(-50));
        });
    }

    [Test]
    public async Task Fade_effect_through_a_patch_fades_over_its_fade_in_and_fade_out_lengths()
    {
        string tonePath = Path.Combine(_directory, "tone.wav");
        WriteTone(tonePath, seconds: 1, levelDb: MusicLevelDb, frequency: 1000);
        Scene scene = CreateScene(seconds: 2);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        EditTools edit = new(manager);
        const double FadeInMs = 100;
        const double FadeOutMs = 200;
        Apply(
            edit,
            new JsonObject { ["Elements"] = new JsonArray(NewSoundElement("Tone", "Tone", 0, 1, zIndex: 0, tonePath)) }
        );
        JsonObject document = session.Documents.Read(session.Root);
        JsonObject toneElement = FindElement(document, "Tone");
        JsonObject toneSound = FindObject(toneElement, "Tone");
        Apply(
            edit,
            PatchObject(
                toneElement,
                toneSound,
                new JsonObject
                {
                    [nameof(Sound.Effect)] = new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(AudioEffectGroup)),
                        [nameof(AudioEffectGroup.Children)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(FadeEffect)),
                                [nameof(FadeEffect.FadeIn)] = "00:00:00.100",
                                [nameof(FadeEffect.FadeOut)] = "00:00:00.200",
                            }
                        ),
                    },
                }
            )
        );

        var sound = (SourceSound)scene.Children.Single().Objects.Single();
        var group = (AudioEffectGroup)sound.Effect.Value!;
        var fade = (FadeEffect)group.Children.Single();
        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(
                sections:
                [
                    new AudioLoudnessSectionInput("first50ms", 0, 0.05),
                    new AudioLoudnessSectionInput("middle", 0.2, 0.7),
                    new AudioLoudnessSectionInput("last50ms", 0.95, 1.0),
                ]
            )
        );
        AudioLoudnessSectionReadings Section(string name) => measured.Sections!.Single(section => section.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(fade.FadeIn.Value, Is.EqualTo(MediaTime.FromSeconds(FadeInMs / 1000)));
            Assert.That(fade.FadeOut.Value, Is.EqualTo(MediaTime.FromSeconds(FadeOutMs / 1000)));
            Assert.That(Section("first50ms").Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb - 6).Within(0.2));
            Assert.That(Section("middle").Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb).Within(0.15));
            Assert.That(
                Section("last50ms").Readings.SamplePeakDbfs,
                Is.EqualTo(MusicLevelDb + 20 * Math.Log10(0.25)).Within(0.2)
            );
        });
    }

    [Test]
    public async Task Loudness_sections_markers_layer_and_solo_or_mute_isolate_one_layer()
    {
        string musicPath = Path.Combine(_directory, "music.wav");
        string voicePath = Path.Combine(_directory, "voice.wav");
        WriteTone(musicPath, seconds: 4, levelDb: MusicLevelDb, frequency: 1000);
        WriteTone(voicePath, seconds: 1, levelDb: -6, frequency: 1000);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        EditTools edit = new(manager);

        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Music bed", "Music", 0, 4, zIndex: 1, musicPath),
                    NewSoundElement("Voice", "Voice", 1, 1, zIndex: 0, voicePath)
                ),
            }
        );
        ToolResult<ApplyEditResponse> layerApply = edit.ApplyEdit(
            patch: new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Voice", [nameof(TimelineLayer.ZIndex)] = 0 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Music", [nameof(TimelineLayer.ZIndex)] = 1 }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );
        Assert.That(layerApply.IsSuccess, Is.True, layerApply.Error?.Message);
        JsonObject document = session.Documents.Read(session.Root);
        Guid voiceLayerId = LayerId(document, "Voice");
        Guid musicLayerId = LayerId(document, "Music");
        string voiceElementId = FindElement(document, "Voice")[nameof(CoreObject.Id)]!.GetValue<string>();
        string musicElementId = FindElement(document, "Music bed")[nameof(CoreObject.Id)]!.GetValue<string>();
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(0), "intro"));
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "speech"));
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "outro"));

        MeasureAudioLoudnessResponse bySections = Read(
            await render.MeasureAudioLoudness(
                sections:
                [
                    new AudioLoudnessSectionInput("silence-gap", 2.2, 2.8),
                    new AudioLoudnessSectionInput("voice", 1.2, 1.8),
                ]
            )
        );
        MeasureAudioLoudnessResponse byMarker = Read(await render.MeasureAudioLoudness(perMarker: true));
        MeasureAudioLoudnessResponse byLayer = Read(await render.MeasureAudioLoudness(layer: 1));
        double mixedDb = 20 * Math.Log10(Math.Pow(10, MusicLevelDb / 20.0) + Math.Pow(10, -6 / 20.0));

        Assert.Multiple(() =>
        {
            Assert.That(
                bySections.Sections!.Select(section => section.Name),
                Is.EqualTo(new[] { "silence-gap", "voice" })
            );
            Assert.That(
                byMarker.Sections!.Select(section => (section.Name, section.Id)),
                Is.EqualTo(
                    new[]
                    {
                        ("intro", scene.Markers[0].Id.Value.ToString()),
                        ("speech", scene.Markers[1].Id.Value.ToString()),
                        ("outro", scene.Markers[2].Id.Value.ToString()),
                    }
                )
            );
            Assert.That(
                byMarker.Sections!.Select(section => section.Readings.SamplePeakDbfs),
                Is.EqualTo(new double?[] { MusicLevelDb, mixedDb, MusicLevelDb }).Within(0.15)
            );
            Assert.That(
                byLayer.Sections!.Select(section => (section.Name, section.Id)),
                Is.EqualTo(new[] { ("Music bed", musicElementId) })
            );
            Assert.That(
                byLayer.Sections!.Single().Readings.SamplePeakDbfs,
                Is.EqualTo(mixedDb).Within(0.15),
                "layer measures the whole mix during the Element, not the layer alone"
            );
        });

        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = musicLayerId.ToString(),
                        [nameof(TimelineLayer.IsSolo)] = true,
                    }
                ),
            }
        );
        MeasureAudioLoudnessResponse solo = Read(await render.MeasureAudioLoudness(layer: 1));
        Assert.That(solo.Sections!.Single().Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb).Within(0.15));
        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = musicLayerId.ToString(),
                        [nameof(TimelineLayer.IsSolo)] = false,
                    }
                ),
            }
        );
        Assert.That(
            Read(await render.MeasureAudioLoudness(layer: 1)).Sections!.Single().Readings.SamplePeakDbfs,
            Is.EqualTo(mixedDb).Within(0.15)
        );

        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = voiceLayerId.ToString(),
                        [nameof(TimelineLayer.IsAudioMuted)] = true,
                    }
                ),
            }
        );
        MeasureAudioLoudnessResponse muted = Read(await render.MeasureAudioLoudness(layer: 1));
        Assert.That(muted.Sections!.Single().Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb).Within(0.15));
        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = voiceLayerId.ToString(),
                        [nameof(TimelineLayer.IsAudioMuted)] = false,
                    }
                ),
            }
        );
        Assert.That(
            Read(await render.MeasureAudioLoudness(layer: 1)).Sections!.Single().Readings.SamplePeakDbfs,
            Is.EqualTo(mixedDb).Within(0.15)
        );
        Assert.Multiple(() =>
        {
            Assert.That(scene.Layers.Single(layer => layer.Id.Value == musicLayerId).IsSolo.Value, Is.False);
            Assert.That(scene.Layers.Single(layer => layer.Id.Value == voiceLayerId).IsAudioMuted.Value, Is.False);
            Assert.That(
                scene.Children.Single(element => element.Id.Value.ToString() == voiceElementId).Start.Value.ToSeconds(),
                Is.EqualTo(1)
            );
        });
    }

    [Test]
    public async Task Equalizer_band_gain_patched_by_band_id_cuts_the_tone_at_that_frequency()
    {
        string tonePath = Path.Combine(_directory, "tone-2000.wav");
        WriteTone(tonePath, seconds: 1, levelDb: MusicLevelDb, frequency: 2000);
        Scene scene = CreateScene(seconds: 2);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        EditTools edit = new(manager);
        Apply(
            edit,
            new JsonObject { ["Elements"] = new JsonArray(NewSoundElement("Tone", "Tone", 0, 1, zIndex: 0, tonePath)) }
        );
        JsonObject document = session.Documents.Read(session.Root);
        JsonObject toneElement = FindElement(document, "Tone");
        JsonObject toneSound = FindObject(toneElement, "Tone");
        Apply(
            edit,
            PatchObject(
                toneElement,
                toneSound,
                new JsonObject
                {
                    [nameof(Sound.Effect)] = new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(AudioEffectGroup)),
                        [nameof(AudioEffectGroup.Children)] = new JsonArray(
                            new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(EqualizerEffect)) }
                        ),
                    },
                }
            )
        );

        document = session.Documents.Read(session.Root);
        toneElement = FindElement(document, "Tone");
        toneSound = FindObject(toneElement, "Tone");
        JsonObject effectGroup = (JsonObject)toneSound[nameof(Sound.Effect)]!;
        JsonObject equalizer = ((JsonArray)effectGroup[nameof(AudioEffectGroup.Children)]!)
            .OfType<JsonObject>()
            .Single();
        JsonArray bands = (JsonArray)equalizer[nameof(EqualizerEffect.Bands)]!;
        float[] frequencies =
        [
            .. bands.OfType<JsonObject>().Select(band => band[nameof(EqualizerBand.Frequency)]!.GetValue<float>()),
        ];
        JsonObject band = bands
            .OfType<JsonObject>()
            .Single(item => item[nameof(EqualizerBand.Frequency)]!.GetValue<float>() == 2000f);

        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = toneElement[nameof(CoreObject.Id)]!.GetValue<string>(),
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = toneSound[nameof(CoreObject.Id)]!.GetValue<string>(),
                                [nameof(Sound.Effect)] = new JsonObject
                                {
                                    [nameof(CoreObject.Id)] = effectGroup[nameof(CoreObject.Id)]!.GetValue<string>(),
                                    [nameof(AudioEffectGroup.Children)] = new JsonArray(
                                        new JsonObject
                                        {
                                            [nameof(CoreObject.Id)] = equalizer[
                                                nameof(CoreObject.Id)
                                            ]!.GetValue<string>(),
                                            [nameof(EqualizerEffect.Bands)] = new JsonArray(
                                                new JsonObject
                                                {
                                                    [nameof(CoreObject.Id)] = band[
                                                        nameof(CoreObject.Id)
                                                    ]!.GetValue<string>(),
                                                    [nameof(EqualizerBand.Gain)] = -3f,
                                                }
                                            ),
                                        }
                                    ),
                                },
                            }
                        ),
                    }
                ),
            }
        );

        var sound = (SourceSound)scene.Children.Single().Objects.Single();
        var group = (AudioEffectGroup)sound.Effect.Value!;
        var equalizerEffect = (EqualizerEffect)group.Children.Single();
        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(sections: [new AudioLoudnessSectionInput("after-cut", 0.2, 0.8)])
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                frequencies,
                Is.EqualTo(new[] { 31f, 62f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f })
            );
            Assert.That(
                equalizerEffect.Bands.Single(item => item.Frequency.Value == 2000f).Gain.Value,
                Is.EqualTo(-3f).Within(1e-4)
            );
            Assert.That(measured.Sections!.Single().Readings.SamplePeakDbfs, Is.EqualTo(MusicLevelDb - 3).Within(0.5));
        });
    }

    [Test]
    public async Task Sound_design_skill_ducking_example_applies_through_apply_edit()
    {
        string skill = BundledAgentToolkitAssets
            .Load()
            .Single(asset => asset.RelativePath == "beutl-agent-sound-design/SKILL.md")
            .Content;
        const string Fence = "```json";
        int start = skill.IndexOf(Fence, StringComparison.Ordinal) + Fence.Length;
        int end = skill.IndexOf("```", start, StringComparison.Ordinal);

        string musicPath = Path.Combine(_directory, "music.wav");
        string voicePath = Path.Combine(_directory, "voice.wav");
        WriteTone(musicPath, seconds: 4, levelDb: MusicLevelDb, frequency: 1000);
        WriteTone(voicePath, seconds: 1, levelDb: -12, frequency: 1000);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        EditTools edit = new(manager);
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Music bed", "Music", 0, 4, zIndex: 1, musicPath),
                    NewSoundElement("Voice", "Voice", 1, 1, zIndex: 0, voicePath)
                ),
            }
        );
        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Voice", [nameof(TimelineLayer.ZIndex)] = 0 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Music", [nameof(TimelineLayer.ZIndex)] = 1 }
                ),
            }
        );
        JsonObject document = session.Documents.Read(session.Root);
        Guid voiceLayerId = LayerId(document, "Voice");
        JsonObject musicElement = FindElement(document, "Music bed");
        JsonObject musicSound = FindObject(musicElement, "Music");
        string effectJson = skill[start..end]
            .Replace("<voice-layer-id>", voiceLayerId.ToString(), StringComparison.Ordinal);
        JsonObject effect = JsonNode.Parse(effectJson)!.AsObject();

        Apply(edit, PatchObject(musicElement, musicSound, new JsonObject { [nameof(Sound.Effect)] = effect }));

        var sound = (SourceSound)scene.Children.Single(e => e.Name.Value == "Music bed").Objects.Single();
        var group = (AudioEffectGroup)sound.Effect.Value!;
        var ducking = (DuckingEffect)group.Children.Single();
        JsonObject duckingJson = (JsonObject)((JsonArray)effect["Children"]!)[0]!;
        MeasureAudioLoudnessResponse measured = Read(
            await render.MeasureAudioLoudness(sections: [new AudioLoudnessSectionInput("voice", 1.2, 1.8)])
        );
        double expected =
            20 * Math.Log10(Math.Pow(10, -12 / 20.0) + Math.Pow(10, (MusicLevelDb - ducking.Reduction.Value) / 20.0));

        Assert.Multiple(() =>
        {
            Assert.That(ducking.SourceLayers.Select(source => source.Id), Is.EqualTo(new[] { voiceLayerId }));
            Assert.That(
                ducking.Threshold.Value,
                Is.EqualTo(duckingJson[nameof(DuckingEffect.Threshold)]!.GetValue<float>())
            );
            Assert.That(
                ducking.Reduction.Value,
                Is.EqualTo(duckingJson[nameof(DuckingEffect.Reduction)]!.GetValue<float>())
            );
            Assert.That(ducking.Attack.Value, Is.EqualTo(duckingJson[nameof(DuckingEffect.Attack)]!.GetValue<float>()));
            Assert.That(
                ducking.Release.Value,
                Is.EqualTo(duckingJson[nameof(DuckingEffect.Release)]!.GetValue<float>())
            );
            Assert.That(measured.Sections!.Single().Readings.SamplePeakDbfs, Is.EqualTo(expected).Within(0.15));
        });
    }

    [Test]
    public async Task Complete_little_scene_follows_the_skill_steps()
    {
        string voicePath = Path.Combine(_directory, "voice-bursts.wav");
        WriteBursts(voicePath, seconds: 1.8, levelDb: -6, frequency: 440, bursts: [(0.1, 0.4), (1.0, 0.4)]);
        string musicPath = Path.Combine(_directory, "music.wav");
        WriteTone(musicPath, seconds: 4, levelDb: -6, frequency: 2000);
        string hitPath = Path.Combine(_directory, "hit.wav");
        const double HitFileTime = 0.2;
        const double HitOffset = 0.05;
        WriteHit(hitPath, seconds: 0.6, hitTime: HitFileTime, hitDuration: 0.004, levelDb: -6);
        Scene scene = CreateScene(seconds: 4);
        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        EditTools edit = new(manager);
        MarkerTools markers = new(manager);
        RenderTools render = TestRenderTools.Create(manager, decoders: _decoders);

        // Three rows, named by content, with starting levels and separate layers.
        Apply(
            edit,
            new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Voice", [nameof(TimelineLayer.ZIndex)] = 0 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Effects", [nameof(TimelineLayer.ZIndex)] = 1 },
                    new JsonObject { [nameof(TimelineLayer.Name)] = "Music", [nameof(TimelineLayer.ZIndex)] = 2 }
                ),
            }
        );
        JsonObject document = session.Documents.Read(session.Root);
        Guid voiceLayerId = LayerId(document, "Voice");
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    NewSoundElement("Voice lines", "Voice", 0.4, 1.8, zIndex: 0, voicePath),
                    NewSoundElement(
                        "Music bed",
                        "Music",
                        0,
                        4,
                        zIndex: 2,
                        musicPath,
                        new JsonObject { [nameof(Sound.Gain)] = 13f }
                    ),
                    NewSoundElement(
                        "Cut hit",
                        "Hit",
                        1.85,
                        0.5,
                        zIndex: 1,
                        hitPath,
                        new JsonObject
                        {
                            [nameof(Sound.OffsetPosition)] = TimeString(HitOffset),
                            [nameof(Sound.Speed)] = 100f,
                        }
                    )
                ),
            }
        );

        // The skill's ducking object, then the fade and band cut on the same music chain.
        string skill = BundledAgentToolkitAssets
            .Load()
            .Single(asset => asset.RelativePath == "beutl-agent-sound-design/SKILL.md")
            .Content;
        const string Fence = "```json";
        int fenceStart = skill.IndexOf(Fence, StringComparison.Ordinal) + Fence.Length;
        int fenceEnd = skill.IndexOf("```", fenceStart, StringComparison.Ordinal);
        JsonObject duckingEffect = JsonNode
            .Parse(
                skill[fenceStart..fenceEnd]
                    .Replace("<voice-layer-id>", voiceLayerId.ToString(), StringComparison.Ordinal)
            )!
            .AsObject();
        document = session.Documents.Read(session.Root);
        JsonObject musicElement = FindElement(document, "Music bed");
        JsonObject musicSound = FindObject(musicElement, "Music");
        Apply(edit, PatchObject(musicElement, musicSound, new JsonObject { [nameof(Sound.Effect)] = duckingEffect }));

        document = session.Documents.Read(session.Root);
        musicElement = FindElement(document, "Music bed");
        musicSound = FindObject(musicElement, "Music");
        JsonObject effectGroup = (JsonObject)musicSound[nameof(Sound.Effect)]!;
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = musicElement[nameof(CoreObject.Id)]!.GetValue<string>(),
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = musicSound[nameof(CoreObject.Id)]!.GetValue<string>(),
                                [nameof(Sound.Effect)] = new JsonObject
                                {
                                    [nameof(CoreObject.Id)] = effectGroup[nameof(CoreObject.Id)]!.GetValue<string>(),
                                    [nameof(AudioEffectGroup.Children)] = new JsonArray(
                                        new JsonObject
                                        {
                                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(FadeEffect)),
                                            [nameof(FadeEffect.FadeIn)] = "00:00:00.020",
                                            [nameof(FadeEffect.FadeOut)] = "00:00:00.400",
                                        },
                                        new JsonObject
                                        {
                                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(EqualizerEffect)),
                                            [nameof(CoreObject.Name)] = "Cut around speech",
                                        }
                                    ),
                                },
                            }
                        ),
                    }
                ),
            }
        );

        document = session.Documents.Read(session.Root);
        musicElement = FindElement(document, "Music bed");
        musicSound = FindObject(musicElement, "Music");
        effectGroup = (JsonObject)musicSound[nameof(Sound.Effect)]!;
        JsonObject equalizer = ((JsonArray)effectGroup[nameof(AudioEffectGroup.Children)]!)
            .OfType<JsonObject>()
            .Single(child => (string?)child["$type"] == IdentityHelper.WriteDiscriminator(typeof(EqualizerEffect)));
        JsonObject equalizerBand = ((JsonArray)equalizer[nameof(EqualizerEffect.Bands)]!)
            .OfType<JsonObject>()
            .Single(band => band[nameof(EqualizerBand.Frequency)]!.GetValue<float>() == 2000f);
        Apply(
            edit,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = musicElement[nameof(CoreObject.Id)]!.GetValue<string>(),
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = musicSound[nameof(CoreObject.Id)]!.GetValue<string>(),
                                [nameof(Sound.Effect)] = new JsonObject
                                {
                                    [nameof(CoreObject.Id)] = effectGroup[nameof(CoreObject.Id)]!.GetValue<string>(),
                                    [nameof(AudioEffectGroup.Children)] = new JsonArray(
                                        new JsonObject
                                        {
                                            [nameof(CoreObject.Id)] = equalizer[
                                                nameof(CoreObject.Id)
                                            ]!.GetValue<string>(),
                                            [nameof(EqualizerEffect.Bands)] = new JsonArray(
                                                new JsonObject
                                                {
                                                    [nameof(CoreObject.Id)] = equalizerBand[
                                                        nameof(CoreObject.Id)
                                                    ]!.GetValue<string>(),
                                                    [nameof(EqualizerBand.Gain)] = -3f,
                                                }
                                            ),
                                        }
                                    ),
                                },
                            }
                        ),
                    }
                ),
            }
        );

        // The hit starts on the cut at 2.0 s: Start = 2.0 - (0.2 - 0.05) = 1.85.
        double hitStart = 2.0 - (HitFileTime - HitOffset);
        Assert.That(
            scene.Children.Single(element => element.Name.Value == "Cut hit").Start.Value.ToSeconds(),
            Is.EqualTo(hitStart).Within(1e-6)
        );

        foreach (
            (double time, string name) in new[]
            {
                (0.0, "music intro"),
                (0.5, "voice 1"),
                (0.9, "gap 1"),
                (1.4, "voice 2"),
                (1.8, "gap 2"),
                (2.0, "hit on cut"),
                (2.1, "music tail"),
            }
        )
        {
            Read(await markers.AddMarker(timeSeconds: time, name: name));
        }

        MeasureAudioLoudnessResponse measured = Read(await render.MeasureAudioLoudness(perMarker: true));

        AudioLoudnessSectionReadings Section(string name) => measured.Sections!.Single(section => section.Name == name);
        Assert.Multiple(() =>
        {
            Assert.That(
                measured.Sections!.Select(section => section.Name),
                Is.EqualTo(new[] { "music intro", "voice 1", "gap 1", "voice 2", "gap 2", "hit on cut", "music tail" })
            );
            Assert.That(Section("music intro").Readings.SamplePeakDbfs, Is.EqualTo(-26.72).Within(0.6));
            Assert.That(Section("voice 1").Readings.SamplePeakDbfs, Is.GreaterThan(-7));
            Assert.That(Section("gap 1").Readings.SamplePeakDbfs, Is.EqualTo(-26.72).Within(0.6));
            Assert.That(Section("voice 2").Readings.SamplePeakDbfs, Is.GreaterThan(-7));
            Assert.That(Section("gap 2").Readings.SamplePeakDbfs, Is.LessThan(-28));
            Assert.That(Section("hit on cut").Readings.SamplePeakDbfs, Is.InRange(-7.5, -5.0));
            Assert.That(Section("music tail").Readings.SamplePeakDbfs, Is.EqualTo(-26.72).Within(0.6));
        });
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private static void Apply(EditTools tools, JsonObject patch)
    {
        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
    }

    private static T Read<T>(ToolResult<T> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    private static string TimeString(double seconds) => TimeSpan.FromSeconds(seconds).ToString("c");

    private Scene CreateScene(double seconds)
    {
        return new Scene(64, 64, "sound-design")
        {
            Uri = new Uri(Path.Combine(_directory, "sound-design.scene")),
            SampleRate = { Value = SampleRate },
            Duration = { Value = MediaTime.FromSeconds(seconds) },
        };
    }

    private static JsonObject NewSoundElement(
        string elementName,
        string soundName,
        double start,
        double length,
        int zIndex,
        string path,
        JsonObject? soundMembers = null
    )
    {
        var sound = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(SourceSound)),
            [nameof(CoreObject.Name)] = soundName,
            [nameof(SourceSound.Source)] = new Uri(path).AbsoluteUri,
        };
        if (soundMembers is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in soundMembers)
                sound[pair.Key] = pair.Value?.DeepClone();
        }

        return new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
            [nameof(CoreObject.Name)] = elementName,
            [nameof(Element.Start)] = TimeString(start),
            [nameof(Element.Length)] = TimeString(length),
            [nameof(Element.ZIndex)] = zIndex,
            [nameof(Element.Objects)] = new JsonArray(sound),
        };
    }

    private static JsonObject AddDuckingPatch(
        JsonObject elementJson,
        JsonObject soundJson,
        Guid voiceLayerId,
        double reduction
    )
    {
        return PatchObject(
            elementJson,
            soundJson,
            new JsonObject
            {
                [nameof(Sound.Effect)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(AudioEffectGroup)),
                    [nameof(AudioEffectGroup.Children)] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(DuckingEffect)),
                            [nameof(CoreObject.Name)] = "Duck music under voice",
                            [nameof(DuckingEffect.SourceLayers)] = new JsonArray(voiceLayerId.ToString()),
                            [nameof(DuckingEffect.Threshold)] = -24f,
                            [nameof(DuckingEffect.Reduction)] = (float)reduction,
                            [nameof(DuckingEffect.Attack)] = 20f,
                            [nameof(DuckingEffect.Release)] = 300f,
                        }
                    ),
                },
            }
        );
    }

    private static JsonObject PatchObject(JsonObject elementJson, JsonObject soundJson, JsonObject soundMembers)
    {
        soundMembers[nameof(CoreObject.Id)] = soundJson[nameof(CoreObject.Id)]!.GetValue<string>();
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = elementJson[nameof(CoreObject.Id)]!.GetValue<string>(),
                    [nameof(Element.Objects)] = new JsonArray(soundMembers),
                }
            ),
        };
    }

    private static JsonObject FindElement(JsonObject document, string name) =>
        ((JsonArray)document["Elements"]!)
            .OfType<JsonObject>()
            .Single(element => (string?)element[nameof(CoreObject.Name)] == name);

    private static JsonObject FindObject(JsonObject elementJson, string name) =>
        ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => (string?)obj[nameof(CoreObject.Name)] == name);

    private Guid LayerId(JsonObject document, string name)
    {
        JsonObject layer = ((JsonArray)document["Layers"]!)
            .OfType<JsonObject>()
            .Single(item => (string?)item[nameof(CoreObject.Name)] == name);
        return Guid.Parse(layer[nameof(CoreObject.Id)]!.GetValue<string>());
    }

    private static void WriteTone(string path, double seconds, double levelDb, double frequency)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        int count = (int)Math.Round(seconds * SampleRate);
        double amplitude = Math.Pow(10, levelDb / 20);
        for (int i = 0; i < count; i++)
        {
            float sample = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / SampleRate));
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }

    private static void WriteHit(string path, double seconds, double hitTime, double hitDuration, double levelDb)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        int count = (int)Math.Round(seconds * SampleRate);
        int hitStart = (int)Math.Round(hitTime * SampleRate);
        int hitCount = (int)Math.Round(hitDuration * SampleRate);
        double amplitude = Math.Pow(10, levelDb / 20);
        for (int i = 0; i < count; i++)
        {
            float sample = 0;
            if (i >= hitStart && i < hitStart + hitCount)
                sample = (float)(amplitude * Math.Cos(2 * Math.PI * 1000 * (i - hitStart) / SampleRate));
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }

    private static void WriteBursts(
        string path,
        double seconds,
        double levelDb,
        double frequency,
        (double Start, double Duration)[] bursts
    )
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        int count = (int)Math.Round(seconds * SampleRate);
        double amplitude = Math.Pow(10, levelDb / 20);
        for (int i = 0; i < count; i++)
        {
            double time = i / (double)SampleRate;
            float sample = 0;
            foreach ((double start, double duration) in bursts)
            {
                if (time >= start && time < start + duration)
                    sample = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * (time - start)));
            }

            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }

    private static void WriteWhoosh(
        string path,
        double seconds,
        double startSeconds,
        double peakSeconds,
        double endSeconds,
        double peakLevelDb
    )
    {
        var random = new Random(5635);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        int count = (int)Math.Round(seconds * SampleRate);
        double peakAmplitude = Math.Pow(10, peakLevelDb / 20);
        for (int i = 0; i < count; i++)
        {
            double time = i / (double)SampleRate;
            double envelope;
            if (time <= startSeconds || time >= endSeconds)
                envelope = 0;
            else if (time <= peakSeconds)
            {
                double rise = (time - startSeconds) / (peakSeconds - startSeconds);
                envelope = rise * (2 - rise);
            }
            else
            {
                envelope = (endSeconds - time) / (endSeconds - peakSeconds);
            }
            float noise = (float)((random.NextDouble() * 2 - 1) * peakAmplitude * envelope);
            writer.WriteSample(noise);
            writer.WriteSample(noise);
        }
    }
}
