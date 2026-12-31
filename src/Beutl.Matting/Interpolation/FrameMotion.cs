namespace Beutl.Matting.Interpolation;

// How two frames of a video move towards a moment between them: from where in each of the two a place of the frame in between comes, and
// how much of the first one is seen there. Both are coarser than the frames, whose own pixels are moved by them.
//
// Width and Height are the size at which the frames were looked at. The first Columns x Rows of Flow are how far to the right the place is
// in the first frame, the next how far down, and then the same for the second one, all in Precision parts of a pixel of that size.
internal sealed record FrameMotion(int Width, int Height, short[] Flow, byte[] Mask)
{
    public const int FlowStep = 8;
    public const int MaskStep = 4;
    public const int Precision = 16;

    public int Columns => GetCells(Width, FlowStep);

    public int Rows => GetCells(Height, FlowStep);

    public int MaskColumns => GetCells(Width, MaskStep);

    public int MaskRows => GetCells(Height, MaskStep);

    public static int GetCells(int side, int step) => (side + step - 1) / step;
}
