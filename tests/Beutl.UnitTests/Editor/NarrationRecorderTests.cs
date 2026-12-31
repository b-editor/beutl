using System.Collections.Concurrent;
using Beutl.Editor.Services.Narration;
using Microsoft.Extensions.Time.Testing;
using NAudio.Wave;

namespace Beutl.UnitTests.Editor;

// With a microphone of 1,000 samples a second, whose samples count up from zero, and a clock that the test sets.
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class NarrationRecorderTests : IDisposable
{
    private const int Rate = 1000;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"beutl-narration-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new();
    private readonly CountingInput _input = new();

    private string FileName => Path.Combine(_folder, "take.wav");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task The_recording_begins_with_what_was_heard_at_the_moment_even_when_it_is_over()
    {
        using var recorder = new NarrationRecorder(_input, _time);
        // The second block comes 70 ms later than it was heard, which says nothing of when that was.
        long start = _time.GetTimestamp();
        await HearAsync(recorder, samples: 500, after: 500);
        await HearAsync(recorder, samples: 500, after: 570);

        recorder.Begin(FileName, start + (long)(0.3 * _time.TimestampFrequency));
        await HearAsync(recorder, samples: 200, after: 130);
        recorder.Stop();

        NarrationTake take = await recorder.Ended.WaitAsync(TestLimits.Hang);
        Assert.That((take.File, take.Length, take.End), Is.EqualTo((FileName, TimeSpan.FromMilliseconds(900), NarrationEnd.Stopped)));
        float[] written = Read();
        Assert.That(written, Has.Length.EqualTo(900));
        Assert.That(written[0], Is.EqualTo(CountingInput.At(300)).Within(1e-5));
        Assert.That(written[^1], Is.EqualTo(CountingInput.At(1199)).Within(1e-5));
        Assert.That(recorder.GetPeaks(80), Has.Length.EqualTo(10), "a peak for each hundredth of a second");
    }

    [Test]
    public async Task A_recording_that_loses_its_microphone_keeps_what_was_said()
    {
        using var recorder = new NarrationRecorder(_input, _time);
        await HearAsync(recorder, samples: 100, after: 100);
        recorder.Begin(FileName, _time.GetTimestamp());
        await HearAsync(recorder, samples: 400, after: 400);
        _input.IsConnected = false;

        NarrationTake take = await recorder.Ended.WaitAsync(TestLimits.Hang);
        Assert.That((take.Length, take.End), Is.EqualTo((TimeSpan.FromMilliseconds(400), NarrationEnd.Disconnected)));
        Assert.That(Read(), Has.Length.EqualTo(400));
    }

    [Test]
    public async Task A_file_that_cannot_be_made_is_not_the_fault_of_the_microphone()
    {
        // No folder can take the place of a file.
        await File.WriteAllTextAsync(_folder, "");
        try
        {
            using var recorder = new NarrationRecorder(_input, _time);
            recorder.Begin(FileName, _time.GetTimestamp());
            _input.Say([0.1f]);
            NarrationTake take = await recorder.Ended.WaitAsync(TestLimits.Hang);
            Assert.That((take.Length, take.End), Is.EqualTo(((TimeSpan?)null, NarrationEnd.WriteFailed)));
        }
        finally
        {
            File.Delete(_folder);
        }
    }

    [Test]
    public async Task A_voice_that_stays_at_the_limit_is_distorted([Values(2, 3)] int samples)
    {
        using var recorder = new NarrationRecorder(_input, _time);
        recorder.Begin(FileName, _time.GetTimestamp());
        await HearAsync(recorder, samples: 100, after: 100);
        _input.Say([.. Enumerable.Repeat(-1f, samples), 0]);
        recorder.Stop();
        Assert.That((await recorder.Ended.WaitAsync(TestLimits.Hang)).IsClipped, Is.EqualTo(samples == 3));
    }

    [Test]
    public async Task Only_a_microphone_that_gives_nothing_at_all_is_silent()
    {
        using var recorder = new NarrationRecorder(_input, _time);
        await HearAsync(recorder, samples: 1000, after: 1000, isSilent: true);
        Assert.That((recorder.SilentFor, recorder.Level), Is.EqualTo((TimeSpan.FromSeconds(1), 0f)));

        await HearAsync(recorder, samples: 10, after: 10);
        Assert.That((recorder.SilentFor.TotalSeconds < 0.02, recorder.Level > 0), Is.EqualTo((true, true)));
    }

    private float[] Read()
    {
        using var reader = new WaveFileReader(FileName);
        var samples = new float[reader.SampleCount];
        for (int i = 0; i < samples.Length; i++) samples[i] = reader.ReadNextSampleFrame()[0];
        return samples;
    }

    // Completes once the recorder has taken what comes after so many milliseconds.
    private async Task HearAsync(NarrationRecorder recorder, int samples, int after, bool isSilent = false)
    {
        _time.Advance(TimeSpan.FromMilliseconds(after));
        await _input.GiveAsync(samples, isSilent).WaitAsync(TestLimits.Hang);
    }

    private sealed class CountingInput : IMicrophoneInput
    {
        private readonly ConcurrentQueue<(float[] Samples, TaskCompletionSource Taken)> _blocks = [];
        private TaskCompletionSource? _taken;
        private int _count;

        public static float At(int index) => 0.1f + (index / 10_000f);

        public int SampleRate => Rate;

        public bool IsConnected { get; set; } = true;

        public void Say(float[] samples) => _blocks.Enqueue((samples, new TaskCompletionSource()));

        public Task GiveAsync(int count, bool isSilent)
        {
            float[] samples = [.. Enumerable.Range(_count, count).Select(i => isSilent ? 0 : At(i))];
            _count += count;
            var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _blocks.Enqueue((samples, taken));
            return taken.Task;
        }

        // The block before is done with when the recorder asks for the next one.
        public int Read(Span<float> samples)
        {
            _taken?.TrySetResult();
            _taken = null;
            if (!_blocks.TryDequeue(out (float[] Samples, TaskCompletionSource Taken) block)) return 0;

            block.Samples.CopyTo(samples);
            _taken = block.Taken;
            return block.Samples.Length;
        }

        public void Dispose()
        {
        }
    }
}
