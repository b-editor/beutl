using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Editor.Services.SoundSync;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.SoundSync;

// Recordings of one talk that are put where their sounds fit, with files that are read as in the app.
[TestFixture]
public sealed class SoundSyncerTests
{
    private readonly float[] _room = TestRoom.Talk(1, 40);
    // When in the room each file starts.
    private readonly Dictionary<Uri, double> _heardFrom = [];
    private string _folder = null!;
    private DecoderRegistry _decoders = null!;
    private SceneHistoryHarness _scene = null!;

    [SetUp]
    public void SetUp()
    {
        _heardFrom.Clear();
        _folder = Directory.CreateTempSubdirectory("beutl-sound-sync-").FullName;
        _decoders = TestMediaHelper.CreateRegistry();
        _scene = new SceneHistoryHarness("sound-sync");
    }

    [TearDown]
    public void TearDown()
    {
        _scene.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task The_recorder_goes_to_the_picture_and_is_linked_with_it()
    {
        string camera = Record("camera", from: 4, seconds: 12);
        string recorder = Record("recorder", from: 2.7183, seconds: 16);
        Element picture = AddVideo(camera, layer: 0, start: 3, length: 12), sound = AddSound(camera, 1, 3, 12), voice = AddSound(recorder, 2, 0, 16);
        _scene.Scene.Groups.Add([picture.Id.Value, sound.Id.Value]);
        Commit();

        SyncResult result = await SyncAsync(picture, voice);

        double off = RoomTimeOf(voice) - RoomTimeOf(sound);
        Assert.Multiple(() =>
        {
            Assert.That(picture.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)), "The picture stays.");
            Assert.That(off, Is.EqualTo(0).Within(0.001));
            Assert.That(voice.Start.Value, Is.EqualTo(voice.Start.Value.RoundToFrame(_scene.Scene.GetFrameRate(), MidpointRounding.AwayFromZero)), "at the start of a frame");
            Assert.That(result.Moves.Single().Key, Is.SameAs(voice));
            Assert.That(result.Moves.Single().Value, Is.EqualTo(3 - 4 + 2.7183).Within(0.001));
            Assert.That(result.CameraSounds, Is.EqualTo(new[] { sound }));
            Assert.That(result.Unmatched, Is.Empty);
            Assert.That(_scene.Scene.FindGroup(voice.Id.Value), Is.EquivalentTo(new[] { picture.Id.Value, sound.Id.Value, voice.Id.Value }));
        });

        SyncResult again = await SyncAsync(picture, sound);
        Assert.That(again.HasChanged, Is.False, "There is nothing left to do.");
        _scene.History.Undo();
        Assert.That((voice.Start.Value, _scene.Scene.Groups.Single().Count), Is.EqualTo((MediaTime.Zero, 2)), "one step");
    }

    [Test]
    public async Task A_locked_sound_of_a_camera_is_not_muted()
    {
        string camera = Record("camera", from: 4, seconds: 12);
        string recorder = Record("recorder", from: 2.7183, seconds: 16);
        Element picture = AddVideo(camera, layer: 0, start: 3, length: 12), sound = AddSound(camera, 1, 3, 12), voice = AddSound(recorder, 2, 0, 16);
        Element free = AddSound(camera, 3, 3, 12);
        _scene.Scene.Groups.Add([picture.Id.Value, sound.Id.Value]);
        sound.IsLocked.Value = true;
        Commit();

        SyncResult result = await SyncAsync(picture, voice);
        Assert.That(result.HasMatch, Is.True);
        Assert.That(result.CameraSounds, Is.Empty);

        CreateSyncer().Mute([sound, free]);
        Assert.That((sound.IsEnabled.Value, free.IsEnabled.Value), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task A_second_take_finds_its_place_by_the_long_recording()
    {
        string recorder = Record("recorder", from: 0, seconds: 34);
        Element first = AddVideo(Record("take 1", from: 3, seconds: 10), 0, 1, 10);
        Element second = AddVideo(Record("take 2", from: 20.25, seconds: 10), 0, 12, 10);
        Element voice = AddSound(recorder, 1, 5, 34);
        Element title = _scene.AddElement(MediaTime.FromSeconds(19), MediaTime.FromSeconds(3), 0);
        Commit();

        SyncResult result = await SyncAsync(first, second, voice);

        Assert.Multiple(() =>
        {
            Assert.That(first.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(RoomTimeOf(second) - RoomTimeOf(first), Is.EqualTo(0).Within(0.001));
            Assert.That(RoomTimeOf(voice) - RoomTimeOf(first), Is.EqualTo(0).Within(0.001));
            Assert.That(voice.Range, Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(32))), "What was before the start is cut off.");
            Assert.That(title.ZIndex.Value, Is.Zero);
            Assert.That(second.ZIndex.Value, Is.EqualTo(2), "The title and the recording are in the way.");
            Assert.That(result.Unmatched, Is.Empty);
        });
    }

    // A Time Stretch effect plays a recording faster or slower than its own speed says (#6851).
    [Test]
    public async Task Recordings_that_an_effect_plays_faster_fit_where_they_are_heard()
    {
        Element camera = AddSound(Record("camera", from: 4, seconds: 12), 0, 3, 8), voice = AddSound(Record("recorder", from: 2.7183, seconds: 16), 1, 0, 10);
        foreach (Element element in new[] { camera, voice }) Stretch(element).Speed.Value = 150;
        Commit();

        await SyncAsync(camera, voice);

        Assert.That(HeardAt(voice, 5), Is.EqualTo(HeardAt(camera, 5)).Within(0.001));

        SyncSource source = SyncSource.Of(voice).Single();
        source.SetSpeed(1.2);
        Assert.That(((double)source.Media.Speed!.Value, source.Speed), Is.EqualTo((80d, 1.2)).Within(1e-5));
        Stretch(voice).Speed.Expression = new StringExpression<float>("150f");
        Assert.That(SyncSource.Of(voice), Is.Empty, "Nobody can tell what is heard when.");

        static TimeStretchEffect Stretch(Element element)
        {
            var sound = element.Objects.OfType<SourceSound>().Single();
            if (sound.Effect.Value is not TimeStretchEffect) sound.Effect.Value = new TimeStretchEffect();
            return (TimeStretchEffect)sound.Effect.Value!;
        }

        double HeardAt(Element element, double time)
        {
            var sound = element.Objects.OfType<SourceSound>().Single();
            return _heardFrom[sound.Source.Value!.Uri] + sound.OffsetPosition.Value.ToSeconds() + ((time - element.Start.Value.ToSeconds()) * 1.5);
        }
    }

    [Test]
    public async Task What_has_no_common_sound_stays_and_is_named()
    {
        Element picture = AddVideo(Record("camera", from: 4, seconds: 12), 0, 3, 12), voice = AddSound(Record("recorder", from: 6, seconds: 12), 1, 0, 12);
        string music = Path.Combine(_folder, "music.wav");
        TestRoom.Write(music, TestRoom.Hear(TestRoom.Talk(7, 20), 0, 20, seed: 8));
        Element other = AddSound(music, 2, 1, 15);
        Commit();

        SyncResult result = await SyncAsync(picture, voice, other);

        Assert.Multiple(() =>
        {
            Assert.That(result.Unmatched, Is.EqualTo(new[] { other }));
            Assert.That(result.HasMatch, Is.True);
            Assert.That(other.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(_scene.Scene.FindGroup(other.Id.Value), Is.Null);
            Assert.That(RoomTimeOf(voice) - RoomTimeOf(picture), Is.EqualTo(0).Within(0.001));
        });
    }

    [Test]
    public async Task What_fits_none_of_the_cuts_of_a_camera_is_named()
    {
        string camera = Record("camera", from: 4, seconds: 12);
        string music = Path.Combine(_folder, "music.wav");
        TestRoom.Write(music, TestRoom.Hear(TestRoom.Talk(7, 20), 0, 20, seed: 8));
        Element first = AddVideo(camera, 0, 0, 5), second = AddVideo(camera, 0, 6, 5), other = AddSound(music, 1, 0, 15);
        Commit();

        SyncResult result = await SyncAsync(first, second, other);

        Assert.That((result.HasMatch, result.HasChanged), Is.EqualTo((false, false)));
        Assert.That(result.Unmatched, Is.EqualTo(new[] { other }));
    }

    [Test]
    public async Task The_camera_stays_audible_when_the_recorder_finds_no_room()
    {
        string camera = Record("camera", from: 4, seconds: 12);
        Element picture = AddVideo(camera, 0, 0, 12), sound = AddSound(camera, 1, 0, 12);
        // Only what was recorded before the camera began.
        Element voice = AddSound(Record("recorder", from: 0, seconds: 16), 2, 5, 3);
        Commit();

        SyncResult result = await SyncAsync(picture, sound, voice);

        Assert.That(result.WithoutRoom, Is.EqualTo(new[] { voice }));
        Assert.That(result.CameraSounds, Is.Empty);
    }

    [Test]
    public void Correcting_the_speed_of_a_recorder_keeps_the_later_takes_at_it()
    {
        // The clock of the recorder runs fast by 40 millionths. The second take is far from the first one, by which the recorder is corrected.
        string first = Path.Combine(_folder, "take 1.wav"), second = Path.Combine(_folder, "take 2.wav"), recorder = Path.Combine(_folder, "recorder.wav");
        string third = Path.Combine(_folder, "take 3.wav");
        Element take1 = AddVideo(first, 0, 10, 600), take2 = AddVideo(second, 0, 3010, 60), voice = AddSound(recorder, 1, 15, 3590);
        Element cut = AddVideo(third, 0, 3081, 1 / 30d);
        MediaTime frame = cut.Length.Value;
        Commit();
        var recorderOfTake1 = new SoundMatch(5, 300, -40e-6);
        var take2OfRecorder = new SoundMatch(2995.02, 3020, null);
        List<SyncPlacement> placements = SyncPlan.Create(SyncBlock.Create(_scene.Scene, [take1, take2, voice, cut]), (one, other) => (one, other) switch
        {
            _ when one == first && other == recorder => recorderOfTake1,
            _ when one == recorder && other == second => take2OfRecorder,
            _ when one == recorder && other == third => new SoundMatch(3066, 3066, null),
            _ => null,
        }).Single().Placements;
        Assert.That(placements.Select(placement => placement.IsDrifting), Is.EqualTo(new[] { true, false, false }));

        CreateSyncer().CorrectSpeed(placements);

        SyncSource heard = SyncSource.Of(voice).Single(), later = SyncSource.Of(take2).Single();
        Assert.Multiple(() =>
        {
            foreach (double at in new[] { 20.0, 300, 600 })
                Assert.That(TimeOf(heard, at) + recorderOfTake1.ShiftAt(at - 10), Is.EqualTo(at - 10).Within(0.001), $"at {at}");
            double middle = later.Start + 30;
            Assert.That(TimeOf(later, middle) + take2OfRecorder.Shift, Is.EqualTo(TimeOf(heard, middle)).Within(0.001));
            Assert.That(placements.Exists(placement => placement.IsDrifting), Is.False);
            Assert.That(cut.Length.Value, Is.EqualTo(frame), "A cut of one frame is still there.");
            Assert.That(_scene.Scene.Start.Value + _scene.Scene.Duration.Value, Is.GreaterThanOrEqualTo(voice.Range.End));
        });

        static double TimeOf(SyncSource source, double at) => source.Offset + ((at - source.Start) * source.Speed);
    }

    // When in the room that is heard which an element plays at the start of the scene.
    private double RoomTimeOf(Element element)
    {
        SyncSource source = SyncSource.Of(element).Single();
        return _heardFrom[new Uri(source.Path)] + source.Offset - (source.Start * source.Speed);
    }

    private SoundSyncer CreateSyncer()
        => new(_scene.Scene, _scene.History, new EditorConfig(), _decoders, new ElementStructureService(_scene.History, new EditorConfig(), _decoders));

    private Task<SyncResult> SyncAsync(params Element[] elements) => CreateSyncer().SyncAsync(elements, null, CancellationToken.None);

    private string Record(string name, double from, double seconds)
    {
        string file = Path.Combine(_folder, $"{name}.wav");
        TestRoom.Write(file, TestRoom.Hear(_room, from, seconds, seed: name.Length));
        _heardFrom[new Uri(file)] = from;
        return file;
    }

    // What a video file sounds like is read from it, so a sound file can stand for it.
    private Element AddVideo(string file, int layer, double start, double length)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(file));
        return Add(new SourceVideo { Source = { Value = source } }, layer, start, length);
    }

    private Element AddSound(string file, int layer, double start, double length)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(file));
        return Add(new SourceSound { Source = { Value = source } }, layer, start, length);
    }

    private Element Add(EngineObject content, int layer, double start, double length)
    {
        Element element = _scene.AddElement(MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer);
        element.Objects.Add(content);
        return element;
    }

    private void Commit() => _scene.History.Commit("Setup");
}
