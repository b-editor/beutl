using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Beutl.Media.Mattes;

namespace Beutl.Matting;

// A click on the frame of an anchor, as the tracker takes it.
internal readonly record struct SubjectClick(float X, float Y, bool Adds);

// Where a track starts: what is followed, as it is on one frame. Its hash names what is followed from it: the same start on the same frame
// gives the same track, whoever made it.
internal abstract class TrackAnchor(int frame)
{
    public int Frame { get; } = frame;

    public abstract string Hash { get; }

    // What is on the frame itself, by which the memory of the tracker starts.
    public abstract TrackEntry Start(ITrackerModel model, IEncodedFrame frame);
}

// The clicks of one subject on one frame, whichever number the subject has.
internal sealed class SubjectAnchor : TrackAnchor
{
    public SubjectAnchor(int frame, ImmutableArray<SubjectClick> clicks)
        : base(frame)
    {
        Clicks = clicks;
        var bytes = new byte[4 + (clicks.Length * 9)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, frame);
        for (int i = 0; i < clicks.Length; i++)
        {
            Span<byte> click = bytes.AsSpan(4 + (i * 9), 9);
            BinaryPrimitives.WriteSingleLittleEndian(click, clicks[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(click[4..], clicks[i].Y);
            click[8] = clicks[i].Adds ? (byte)1 : (byte)0;
        }

        Hash = Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 16));
    }

    // In the order they were made, which decides what they pick.
    public ImmutableArray<SubjectClick> Clicks { get; }

    public override string Hash { get; }

    public override TrackEntry Start(ITrackerModel model, IEncodedFrame frame)
        => TrackEntry.Of(SubjectTracker.Select(model, frame, Clicks));
}

// The anchors of the picked subjects of one file. The mask of a subject on a frame comes from its last anchor at or before the frame,
// followed forwards, and else from its first anchor, followed backwards. So the track of an anchor depends on its own clicks alone.
internal sealed class SubjectAnchors
{
    private readonly ImmutableArray<ImmutableArray<SubjectAnchor>> _subjects;

    private SubjectAnchors(ImmutableArray<ImmutableArray<SubjectAnchor>> subjects) => _subjects = subjects;

    public bool IsEmpty => _subjects.IsEmpty;

    // One list of anchors by frame for each subject.
    public ImmutableArray<ImmutableArray<SubjectAnchor>> Subjects => _subjects;

    // An image has the one frame 0. A frame whose clicks only take away defines no subject, and is left out.
    public static SubjectAnchors Of(BackgroundRemovalPicks picks, bool isStill)
    {
        var subjects = picks
            .Where(pick => !isStill || pick.Frame == 0)
            .GroupBy(pick => pick.Subject)
            .Select(subject => subject
                .GroupBy(pick => pick.Frame)
                .Where(frame => frame.Any(pick => pick.Adds))
                .OrderBy(frame => frame.Key)
                .Select(frame => new SubjectAnchor(frame.Key, [.. frame.Select(pick => new SubjectClick(pick.X, pick.Y, pick.Adds))]))
                .ToImmutableArray())
            .Where(anchors => !anchors.IsEmpty)
            .ToImmutableArray();
        return new SubjectAnchors(subjects);
    }

    // The anchor of each subject that rules a frame.
    public IEnumerable<SubjectAnchor> Ruling(int frame) => _subjects.Select(anchors => Ruling(anchors, frame));

    public static SubjectAnchor Ruling(ImmutableArray<SubjectAnchor> anchors, int frame)
    {
        SubjectAnchor ruling = anchors[0];
        foreach (SubjectAnchor anchor in anchors)
        {
            if (anchor.Frame <= frame)
                ruling = anchor;
        }

        return ruling;
    }

    // Names the anchors that rule a frame, by which its matte is kept. A correction changes it from its frame on, and only there.
    public string GetSetName(int frame)
    {
        string joined = string.Join(',', Ruling(frame).Select(anchor => anchor.Hash).Order(StringComparer.Ordinal));
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(joined)).AsSpan(0, 8));
    }

    // The names of every set that rules some frame: they change at the anchors alone.
    public IEnumerable<string> SetNames
        => _subjects.SelectMany(anchors => anchors.Select(anchor => anchor.Frame)).Append(0).Distinct().Select(GetSetName).Distinct();
}
