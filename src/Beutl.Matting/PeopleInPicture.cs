namespace Beutl.Matting;

/// <summary>Where a person or a face is, in fractions of the width and the height of the picture.</summary>
public readonly record struct PersonBox(float X, float Y, float Width, float Height, float Score)
{
    /// <summary>The middle, from left to right.</summary>
    public float CenterX => X + (Width / 2);

    /// <summary>The middle, from top to bottom.</summary>
    public float CenterY => Y + (Height / 2);

    /// <summary>How much of the picture it takes.</summary>
    public float Area => Width * Height;

    /// <summary>Whether a point is in it.</summary>
    public bool Contains(float x, float y) => x >= X && x <= X + Width && y >= Y && y <= Y + Height;

    /// <summary>How much of the two boxes together is in both, from 0 to 1.</summary>
    public float OverlapWith(PersonBox other)
    {
        float width = MathF.Min(X + Width, other.X + other.Width) - MathF.Max(X, other.X);
        float height = MathF.Min(Y + Height, other.Y + other.Height) - MathF.Max(Y, other.Y);
        if (width <= 0 || height <= 0)
            return 0;
        float shared = width * height;
        return shared / (Area + other.Area - shared);
    }
}

/// <summary>The people that are seen in a picture, and the faces that are.</summary>
public sealed record PeopleInPicture(IReadOnlyList<PersonBox> People, IReadOnlyList<PersonBox> Faces)
{
    /// <summary>Of a picture without anybody.</summary>
    public static PeopleInPicture Empty { get; } = new([], []);
}
