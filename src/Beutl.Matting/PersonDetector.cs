using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace Beutl.Matting;

// Finds the people in a picture, whichever way they face. It is used from one thread at a time.
internal interface IPersonDetector : IDisposable
{
    // Looks at an opaque picture in sRGB with 8 bits a channel, red first.
    PeopleInPicture Find(SKBitmap picture);
}

// YOLOX-s (https://github.com/Megvii-BaseDetection/YOLOX, Apache-2.0) for the people, and YuNet
// (https://github.com/opencv/opencv_zoo, MIT) for their faces.
internal sealed class PersonDetector : IPersonDetector
{
    // The side of the square that YOLOX looks at, and the longer side of what YuNet does.
    public const int Side = 640;
    // What is less sure is more often a thing, or a part of somebody.
    private const float LeastScore = 0.6f;
    private const float PeopleOverlap = 0.45f;
    private const float FacesOverlap = 0.3f;
    private const int PersonValues = 85;
    private static readonly int[] s_strides = [8, 16, 32];
    // The processor of a computer of today takes longer.
    private static readonly TimeSpan s_surelyFaster = TimeSpan.FromMilliseconds(120);

    private readonly OnnxGraph _people;
    // Takes the processor a few milliseconds, and its pictures have any shape.
    private readonly OnnxGraph _faces;
    private readonly MatteDeviceChoice _choice;
    private readonly float[] _square = new float[3 * Side * Side];
    private bool? _usesGpu;

    public PersonDetector(string folder, MatteDeviceChoice choice)
    {
        _people = new OnnxGraph(Path.Combine(folder, PersonDetectorComponent.PeopleFile));
        _faces = new OnnxGraph(Path.Combine(folder, PersonDetectorComponent.FacesFile));
        _choice = choice;
    }

    public PeopleInPicture Find(SKBitmap picture)
    {
        float scale = Side / (float)Math.Max(picture.Width, picture.Height);
        int width = Math.Clamp((int)MathF.Round(picture.Width * scale), 1, Side);
        int height = Math.Clamp((int)MathF.Round(picture.Height * scale), 1, Side);
        using SKBitmap small = MattePictures.Scale(picture, width, height);
        return new PeopleInPicture(FindPeople(small), FindFaces(small));
    }

    public void Dispose()
    {
        _people.Dispose();
        _faces.Dispose();
    }

    private List<PersonBox> FindPeople(SKBitmap picture)
    {
        // What the picture leaves of the square has the gray that the network was trained with.
        Fill(picture, _square, Side, Side, rest: 114);
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(_square, [1, 3, Side, Side]);
        var inputs = new Dictionary<string, OrtValue> { ["images"] = input };
        _usesGpu ??= _choice.Choose(_people, inputs, s_surelyFaster);
        return _people.Run(_usesGpu.Value, inputs, output => ReadPeople(output("output").GetTensorDataAsSpan<float>(), picture.Width, picture.Height));
    }

    private List<PersonBox> FindFaces(SKBitmap picture)
    {
        int width = RoundUp(picture.Width);
        int height = RoundUp(picture.Height);
        var values = new float[3 * width * height];
        Fill(picture, values, width, height, rest: 0);
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(values, [1, 3, height, width]);
        return _faces.Run(
            usesGpu: false, new Dictionary<string, OrtValue> { ["input"] = input },
            output => ReadFaces(name => output(name).GetTensorDataAsSpan<float>(), width, picture.Width, picture.Height));

        static int RoundUp(int length) => (length + 31) / 32 * 32;
    }

    internal static List<PersonBox> ReadPeople(ReadOnlySpan<float> values, int width, int height)
    {
        var found = new List<PersonBox>();
        int at = 0;
        foreach (int stride in s_strides)
        {
            int cells = Side / stride;
            for (int y = 0; y < cells; y++)
            {
                for (int x = 0; x < cells; x++, at += PersonValues)
                {
                    // The first of the things that it knows is a person.
                    float score = values[at + 4] * values[at + 5];
                    if (score >= LeastScore)
                        Add(found, (values[at] + x) * stride, (values[at + 1] + y) * stride, MathF.Exp(values[at + 2]) * stride, MathF.Exp(values[at + 3]) * stride, score, width, height);
                }
            }
        }

        return RemoveDoubles(found, PeopleOverlap);
    }

    internal delegate ReadOnlySpan<float> FindOutput(string name);

    internal static List<PersonBox> ReadFaces(FindOutput output, int paddedWidth, int width, int height)
    {
        var found = new List<PersonBox>();
        foreach (int stride in s_strides)
        {
            ReadOnlySpan<float> kinds = output($"cls_{stride}");
            ReadOnlySpan<float> objects = output($"obj_{stride}");
            ReadOnlySpan<float> boxes = output($"bbox_{stride}");
            int columns = paddedWidth / stride;
            for (int i = 0; i < kinds.Length; i++)
            {
                float score = MathF.Sqrt(Math.Clamp(kinds[i], 0, 1) * Math.Clamp(objects[i], 0, 1));
                if (score < LeastScore)
                    continue;
                ReadOnlySpan<float> box = boxes.Slice(i * 4, 4);
                Add(found, ((i % columns) + box[0]) * stride, ((i / columns) + box[1]) * stride, MathF.Exp(box[2]) * stride, MathF.Exp(box[3]) * stride, score, width, height);
            }
        }

        return RemoveDoubles(found, FacesOverlap);
    }

    // As far as it is in the picture.
    private static void Add(List<PersonBox> found, float centerX, float centerY, float boxWidth, float boxHeight, float score, int width, int height)
    {
        float left = Math.Clamp(centerX - (boxWidth / 2), 0, width);
        float top = Math.Clamp(centerY - (boxHeight / 2), 0, height);
        float right = Math.Clamp(centerX + (boxWidth / 2), 0, width);
        float bottom = Math.Clamp(centerY + (boxHeight / 2), 0, height);
        if (right > left && bottom > top)
            found.Add(new PersonBox(left / width, top / height, (right - left) / width, (bottom - top) / height, score));
    }

    // Several cells see the same person. The one that is the surest stays.
    private static List<PersonBox> RemoveDoubles(List<PersonBox> found, float overlap)
    {
        found.Sort(static (one, other) => other.Score.CompareTo(one.Score));
        var kept = new List<PersonBox>();
        foreach (PersonBox box in found)
        {
            if (kept.TrueForAll(other => other.OverlapWith(box) <= overlap))
                kept.Add(box);
        }

        return kept;
    }

    // Both networks want the channels one after the other from 0 to 255, blue first, with the picture at the upper left.
    private static void Fill(SKBitmap picture, float[] values, int width, int height, float rest)
    {
        Array.Fill(values, rest);
        ReadOnlySpan<byte> pixels = picture.GetPixelSpan();
        for (int channel = 0; channel < 3; channel++)
        {
            Span<float> plane = values.AsSpan(channel * width * height, width * height);
            for (int y = 0; y < picture.Height; y++)
            {
                ReadOnlySpan<byte> row = pixels.Slice(y * picture.RowBytes, picture.Width * 4);
                Span<float> line = plane.Slice(y * width, picture.Width);
                for (int x = 0; x < line.Length; x++)
                    line[x] = row[(x * 4) + 2 - channel];
            }
        }
    }
}
