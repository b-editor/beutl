using System.Buffers.Binary;
using System.Diagnostics;
using Beutl.Audio;
using Beutl.PreviewStreaming;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// The packets of a preview stream from another computer: their order, the pictures in them, and when each is due.
public sealed class PreviewReceivingTests
{
    private const uint Source = 0x42545001;

    private readonly List<byte[]> _reports = [];
    private readonly List<RtpPacket> _ready = [];
    private RtpReceiver _receiver = null!;

    [SetUp]
    public void SetUp()
    {
        _reports.Clear();
        _ready.Clear();
        _receiver = new RtpReceiver(_reports.Add);
    }

    private static byte[] Packet(int number, uint timestamp = 0, bool isLast = false, params byte[] payload)
    {
        byte[] packet = [0x80, (byte)(isLast ? 0xe0 : 0x60), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. payload];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)number);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), Source);
        return packet;
    }

    private void Receive(int number, double milliseconds = 0) => _receiver.Add(Packet(number, payload: (byte)number), TimeSpan.FromMilliseconds(milliseconds), _ready);

    private int[] Ready => [.. _ready.Select(packet => (int)packet.Payload.Span[0])];

    // The packets that a report asks for.
    private static int[] ReadRequest(byte[] report)
    {
        Assert.That((report[0], report[1]), Is.EqualTo(((byte)0x81, (byte)205)));
        Assert.That(BinaryPrimitives.ReadUInt16BigEndian(report.AsSpan(2)), Is.EqualTo(report.Length / 4 - 1));
        Assert.That(BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(8)), Is.EqualTo(Source));
        var numbers = new List<int>();
        for (int at = 12; at < report.Length; at += 4)
        {
            int first = BinaryPrimitives.ReadUInt16BigEndian(report.AsSpan(at)), following = BinaryPrimitives.ReadUInt16BigEndian(report.AsSpan(at + 2));
            numbers.Add(first);
            numbers.AddRange(Enumerable.Range(1, 16).Where(i => (following & (1 << (i - 1))) != 0).Select(i => (first + i) & 0xffff));
        }

        return [.. numbers];
    }

    [Test]
    public void Packets_come_out_in_their_order_across_the_end_of_the_numbers()
    {
        foreach (int number in new[] { 65534, 65535, 1, 0, 2, 1 }) Receive(number);

        Assert.That(Ready, Is.EqualTo(new[] { 254, 255, 0, 1, 2 }));
        Assert.That(_ready.Any(packet => packet.HasGap), Is.False);
        Assert.That(_receiver.IsMissing, Is.False);
    }

    [Test]
    public void The_first_packet_can_have_any_number([Values(0, 1, 32767, 32768, 65535)] int number)
    {
        _receiver.Update(default, _ready);
        Receive(number);
        Receive(number + 1);
        Assert.That(Ready, Is.EqualTo(new[] { number & 0xff, (number + 1) & 0xff }));
        Assert.That(_ready.Any(packet => packet.HasGap), Is.False);
    }

    [Test]
    public void What_is_missing_is_asked_for_until_it_comes()
    {
        Receive(10);
        Receive(13, 1);
        Assert.That(Ready, Is.EqualTo(new[] { 10 }));
        Assert.That(ReadRequest(_reports.Single()), Is.EqualTo(new[] { 11, 12 }));

        Receive(12, 10);
        _receiver.Update(TimeSpan.FromMilliseconds(30), _ready);
        Assert.That(_reports, Has.Count.EqualTo(1), "It is on its way.");
        _receiver.Update(TimeSpan.FromMilliseconds(41), _ready);
        Assert.That(ReadRequest(_reports[1]), Is.EqualTo(new[] { 11 }));

        Receive(11, 60);
        Assert.That(Ready, Is.EqualTo(new[] { 10, 11, 12, 13 }));
        Assert.That(_ready.Any(packet => packet.HasGap), Is.False);
    }

    [Test]
    public void One_request_names_all_that_are_missing()
    {
        Receive(100);
        Receive(140);
        Assert.That(ReadRequest(_reports.Single()), Is.EqualTo(Enumerable.Range(101, 39)));
    }

    [Test]
    public void What_does_not_come_in_time_is_given_up()
    {
        Receive(10);
        Receive(12, 1);
        Receive(13, 100);
        Assert.That(Ready, Is.EqualTo(new[] { 10 }));

        _receiver.Update(TimeSpan.FromMilliseconds(1) + RtpReceiver.Patience, _ready);
        Assert.That(Ready, Is.EqualTo(new[] { 10, 12, 13 }));
        Assert.That(_ready.Select(packet => packet.HasGap), Is.EqualTo(new[] { false, true, false }));
        Receive(11, 300);
        Assert.That(_ready, Has.Count.EqualTo(3), "It comes too late.");
    }

    [Test]
    public void After_a_long_break_it_goes_on_with_what_comes()
    {
        Receive(10);
        Receive(10 + RtpReceiver.Capacity + 1, 1);
        Assert.That(_ready, Has.Count.EqualTo(2));
        Assert.That(_ready[1].HasGap, Is.True);
        Assert.That(_reports, Is.Empty);
    }

    // As from a sender that wants this computer to remember all of them.
    [Test]
    public void Only_so_many_packets_are_waited_for()
    {
        Receive(0);
        for (int number = 1000; number < 100_000; number += 1000) Receive(number, number / 1000);
        // Each jump goes beyond what is waited for, so that it goes on from there.
        Assert.That(_ready, Has.Count.GreaterThan(40));
        Assert.That(_reports.Sum(report => report.Length), Is.LessThan(100 * 256));
    }

    [Test]
    public void The_header_can_have_an_extension_and_padding_and_reports_are_left_out()
    {
        byte[] packet = Packet(1, 900, isLast: true, 0xbe, 0xde, 0, 1, 1, 2, 3, 4, 42, 43, 0, 2);
        packet[0] |= 0x30;
        _receiver.Add(packet, default, _ready);
        Assert.That(_ready.Single().Payload.ToArray(), Is.EqualTo(new byte[] { 42, 43 }));
        Assert.That((_ready[0].Timestamp, _ready[0].IsLast), Is.EqualTo((900u, true)));

        byte[] report = Packet(2);
        report[1] = 200;
        foreach (byte[] other in new[] { report, [], [0x80], Packet(3)[..11] }) _receiver.Add(other, default, _ready);
        byte[] cut = Packet(4);
        cut[0] |= 0x10;
        _receiver.Add(cut, default, _ready);
        Assert.That(_ready, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_key_frame_is_asked_for_once_the_source_is_known()
    {
        _receiver.RequestKeyFrame();
        Assert.That(_reports, Is.Empty);

        Receive(1);
        _receiver.RequestKeyFrame();
        byte[] report = _reports.Single();
        Assert.That((report.Length, report[0], report[1], report[3]), Is.EqualTo((12, (byte)0x81, (byte)206, (byte)2)));
        Assert.That(BinaryPrimitives.ReadUInt32BigEndian(report.AsSpan(8)), Is.EqualTo(Source));
    }

    // ---- the pictures

    // As the packetizer of the native transport writes it: with the number of the picture in two bytes.
    private static RtpPacket Part(bool begins, bool isLast, bool hasGap, params byte[] data)
        => new(3000, isLast, hasGap, (byte[])[(byte)(begins ? 0x90 : 0x80), 0x80, 0x80, 1, .. data]);

    [Test]
    public void A_picture_is_put_together_from_its_packets()
    {
        var frames = new Vp8Frames();
        Assert.That(frames.NeedsKeyFrame, Is.True);
        Assert.That(frames.Add(Part(begins: true, isLast: false, hasGap: false, 0x10, 1)), Is.Null);
        Vp8Frame? frame = frames.Add(Part(begins: false, isLast: true, hasGap: false, 2, 3));
        Assert.That(frame!.Value.Data, Is.EqualTo(new byte[] { 0x10, 1, 2, 3 }));
        Assert.That((frame.Value.Timestamp, frame.Value.IsKey, frames.NeedsKeyFrame), Is.EqualTo((3000u, true, false)));

        // The shortest header, and one with every field.
        Assert.That(frames.Add(new RtpPacket(6000, true, false, new byte[] { 0x10, 0x11, 9 }))!.Value.Data, Is.EqualTo(new byte[] { 0x11, 9 }));
        Assert.That(frames.Add(new RtpPacket(9000, true, false, new byte[] { 0x90, 0xf0, 0x05, 7, 0x20, 0x11, 8 }))!.Value.Data, Is.EqualTo(new byte[] { 0x11, 8 }));
    }

    [Test]
    public void After_a_loss_there_is_no_picture_before_one_that_needs_no_other()
    {
        var frames = new Vp8Frames();
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x11)), Is.Null, "It builds on one that never came.");
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x10)), Is.Not.Null);
        frames.Add(Part(begins: true, isLast: false, hasGap: false, 0x11));
        Assert.That(frames.Add(Part(begins: false, isLast: true, hasGap: true, 1)), Is.Null);
        Assert.That(frames.NeedsKeyFrame, Is.True);
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x11)), Is.Null);
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x10)), Is.Not.Null);
        Assert.That(frames.NeedsKeyFrame, Is.False);
    }

    [Test]
    public void A_picture_without_an_end_is_dropped()
    {
        var frames = new Vp8Frames();
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x10)), Is.Not.Null);
        frames.Add(Part(begins: true, isLast: false, hasGap: false, 0x11));
        byte[] part = [0x80, 0x80, 0x80, 1, .. new byte[1024 * 1024]];
        for (int i = 0; i < 4; i++) Assert.That(frames.Add(new RtpPacket(3000, false, false, part)), Is.Null);
        Assert.That(frames.NeedsKeyFrame, Is.True);
        Assert.That(frames.Add(Part(begins: false, isLast: true, hasGap: false, 1)), Is.Null);

        // One that goes on with another time.
        frames.Add(Part(begins: true, isLast: false, hasGap: false, 0x10));
        Assert.That(frames.Add(new RtpPacket(6000, true, false, new byte[] { 0x80, 0x80, 0x80, 1, 2 })), Is.Null);
        Assert.That(frames.Add(Part(begins: true, isLast: true, hasGap: false, 0x10)), Is.Not.Null);
    }

    [Test]
    public void Broken_packets_give_no_picture()
    {
        var frames = new Vp8Frames();
        foreach (byte[] payload in new byte[][] { [], [0x90], [0x90, 0x80], [0x90, 0xf0, 0x80, 1], [0x10] })
            Assert.That(frames.Add(new RtpPacket(0, true, false, payload)), Is.Null);
    }

    // ---- the time

    [Test]
    public void The_packets_that_take_the_least_time_say_when_the_others_are_due()
    {
        var clock = new RtpClock(1000, new StreamClock { Delay = TimeSpan.FromMilliseconds(100) });
        // Sent every 20 ms from a time that ends the 32 bits, and here after 50 ms, or up to 40 ms later.
        long first = clock.Add(uint.MaxValue - 9, TimeSpan.FromMilliseconds(90));
        long second = clock.Add(10, TimeSpan.FromMilliseconds(70));
        long third = clock.Add(30, TimeSpan.FromMilliseconds(110));
        Assert.That((second - first, third - first), Is.EqualTo((20L, 40L)));
        Assert.That(clock.GetDue(first).TotalMilliseconds, Is.EqualTo(150).Within(0.01));
        Assert.That(clock.GetDue(third).TotalMilliseconds, Is.EqualTo(190).Within(0.01));
        Assert.That(clock.GetTime(TimeSpan.FromMilliseconds(190)), Is.EqualTo(third));
    }

    [Test]
    public void A_clock_that_drifts_is_followed()
    {
        var clock = new RtpClock(1000, new StreamClock { Delay = TimeSpan.Zero });
        long time = 0;
        // The other computer's clock is one in a thousand slower, so that everything seems to take longer.
        for (int i = 0; i <= 120; i++) time = clock.Add((uint)(i * 1000), TimeSpan.FromMilliseconds(i * 1001));
        Assert.That(clock.GetDue(time).TotalMilliseconds, Is.EqualTo(120 * 1001).Within(61));
    }

    // The window can stay open over night. Half of the 32 bits last for six and a half hours of the pictures.
    [Test]
    public void After_a_long_time_without_a_picture_the_next_one_is_due_when_it_comes([Values(1, 7, 14, 30)] int hours)
    {
        var clock = new RtpClock(90000, new StreamClock { Delay = TimeSpan.Zero });
        var first = TimeSpan.FromSeconds(1000);
        TimeSpan second = first + TimeSpan.FromHours(hours);
        long before = clock.Add(unchecked((uint)(long)(first.TotalSeconds * 90000)), TimeSpan.Zero);
        long time = clock.Add(unchecked((uint)(long)(second.TotalSeconds * 90000)), TimeSpan.FromHours(hours) + TimeSpan.FromMilliseconds(20));
        Assert.That(time - before, Is.EqualTo(hours * 3600L * 90000));
    }

    // Each comes later than it was sent by the time that it took to make, which is longer for a picture.
    [Test]
    public void A_picture_and_its_sound_are_due_together([Values] bool isPictureFirst)
    {
        var stream = new StreamClock();
        RtpClock pictures = new(90000, stream), sounds = new(48000, stream);
        var sent = TimeSpan.FromSeconds(12345);
        long picture = 0, sound = 0;
        for (int i = 0; i < 2; i++)
        {
            if (i == (isPictureFirst ? 0 : 1)) picture = pictures.Add((uint)(sent.TotalSeconds * 90000), TimeSpan.FromMilliseconds(80));
            else sound = sounds.Add((uint)(sent.TotalSeconds * 48000), TimeSpan.FromMilliseconds(15));
        }

        Assert.That(pictures.GetDue(picture), Is.EqualTo(TimeSpan.FromMilliseconds(15) + StreamClock.UsualDelay));
        Assert.That(sounds.GetDue(sound), Is.EqualTo(pictures.GetDue(picture)));
    }

    [Test]
    public void Tracks_that_count_from_other_moments_are_due_when_they_come()
    {
        var stream = new StreamClock();
        RtpClock pictures = new(90000, stream), sounds = new(48000, stream);
        long picture = pictures.Add(4_000_000_000, TimeSpan.FromMilliseconds(80)), sound = sounds.Add(7, TimeSpan.FromMilliseconds(15));
        Assert.That(pictures.GetDue(picture), Is.EqualTo(TimeSpan.FromMilliseconds(80) + StreamClock.UsualDelay));
        Assert.That(sounds.GetDue(sound), Is.EqualTo(TimeSpan.FromMilliseconds(15) + StreamClock.UsualDelay));
    }

    // ---- the sound

    // A device that plays what it has when the test lets time pass. Those of Windows say that they play as soon as they have something to, and
    // the others only once they do.
    private sealed class FakeSink(bool isOfWindows) : IAudioSink
    {
        private readonly Queue<(long End, float[] Samples)> _queued = new();
        private long _end;

        public List<float> Heard { get; } = [];

        public int BufferCount => 2;

        public long PlayedSamples { get { lock (_queued) return field; } private set; }

        public int ProcessedBufferCount { get { lock (_queued) return _queued.Count(buffer => buffer.End <= PlayedSamples); } }

        public bool IsPlaying { get { lock (_queued) return (HasStarted || isOfWindows) && _queued.Any(buffer => buffer.End > PlayedSamples); } }

        public bool HasStarted { get; private set; }

        public bool HasStopped { get; private set; }

        public void QueueBuffer(AudioBuffer? audio)
        {
            lock (_queued) _queued.Enqueue((_end += audio!.SampleCount, audio.GetChannelData(0).ToArray()));
        }

        public void RequeueProcessedBuffer(AudioBuffer? audio)
        {
            lock (_queued) Heard.AddRange(_queued.Dequeue().Samples);
            QueueBuffer(audio);
        }

        public void ReleaseProcessedBuffers() => throw new NotSupportedException();

        public void Play() => HasStarted = true;

        public void Stop() => HasStopped = true;

        // The time of a device that never waits for anything new.
        public void PlayUntil(long sample)
        {
            lock (_queued) if (HasStarted) PlayedSamples = Math.Min(sample, _end);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TestLimits.Hang) Assert.Fail(message);
            await Task.Delay(1);
        }
    }

    [Test]
    public async Task Sound_is_heard_when_it_is_due([Values] bool isOnWindows)
    {
        const int rate = 48000, packet = 960;
        long now = 0;
        var clock = new RtpClock(rate, new StreamClock());
        var sink = new FakeSink(isOnWindows);
        int opened = 0;
        await using var sound = new PreviewSound(clock, () => TimeSpan.FromMilliseconds(Interlocked.Read(ref now)), () =>
        {
            opened++;
            return new PreviewSoundDevice(sink);
        });
        long first = -1;
        // A step of the value for each packet of 20 ms, and one that is lost.
        for (int i = 0; i < 100; i++)
        {
            Interlocked.Exchange(ref now, i * 20);
            long time = clock.Add((uint)(i * packet), TimeSpan.FromMilliseconds(i * 20));
            if (first < 0) first = time;
            if (i != 40) sound.Add(time, [.. Enumerable.Repeat((i + 1) / 100f, packet * 2)]);
            await UntilAsync(() => sink.HasStarted, "Nothing plays.");
            long expected = sink.PlayedSamples;
            sink.PlayUntil(i * packet);
            // The device asks for more within its next look.
            if (sink.PlayedSamples > expected)
                await UntilAsync(() => sink.ProcessedBufferCount == 0, "The device runs out.");
        }

        sound.Stop();
        await UntilAsync(() => sink.HasStopped, "The device plays on.");
        Assert.That(opened, Is.EqualTo(1));
        float[] heard = [.. sink.Heard];
        // The first sample is heard as much later as the clock says.
        int start = Array.FindIndex(heard, value => value > 0), delay = (int)(clock.Delay.TotalSeconds * rate);
        Assert.That(start, Is.EqualTo(delay).Within(rate * 60 / 1000));
        int[] steps = [.. heard.Skip(start).Chunk(packet).Take(60).Select(chunk => (int)Math.Round(chunk[packet / 2] * 100))];
        Assert.That(steps, Is.EqualTo(Enumerable.Range(1, 60).Select(i => i == 41 ? 0 : i)));
    }
}
